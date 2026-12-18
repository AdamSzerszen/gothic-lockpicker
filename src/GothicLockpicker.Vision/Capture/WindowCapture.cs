using System.Runtime.InteropServices;
using GothicLockpicker.Core.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using static GothicLockpicker.Vision.Capture.NativeMethods;

namespace GothicLockpicker.Vision.Capture;

/// <summary>
/// Captures the client area of the game window with Windows.Graphics.Capture (works for borderless / windowed
/// DirectX games, including when other windows overlap). The capture session is created lazily on the first
/// <see cref="TryCapture"/>, recreated when the window handle changes, the window is resized or the D3D device is lost.
/// Falls back to <see cref="GdiWindowCapture"/> logic when WGC is not available. Thread-safe.
/// </summary>
public sealed class WindowCapture : IFrameSource
{
    private readonly object _gate = new();
    private readonly IGameWindow _window;
    private readonly ILogger _logger;
    private WgcSession? _session;
    private nint _gdiFallbackHwnd;
    private bool _gdiLogged;
    private bool _disposed;

    public WindowCapture(IGameWindow window, ILogger<WindowCapture>? logger = null)
    {
        _window = window;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>True if the OS supports Windows.Graphics.Capture.</summary>
    public static bool IsSupported
    {
        get
        {
            try
            {
                return GraphicsCaptureSession.IsSupported();
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Allow the GDI (PrintWindow/BitBlt) fallback when WGC cannot be started.</summary>
    public bool AllowGdiFallback { get; init; } = true;

    /// <summary>How long the first capture waits for the first WGC frame.</summary>
    public TimeSpan FirstFrameTimeout { get; init; } = TimeSpan.FromMilliseconds(1000);

    public string Name => _gdiFallbackHwnd != 0 ? "wgc(gdi-fallback)" : "wgc";

    /// <summary>True when the last capture used the GDI fallback.</summary>
    public bool UsingGdiFallback => _gdiFallbackHwnd != 0;

    public CapturedFrame? TryCapture()
    {
        lock (_gate)
        {
            if (_disposed)
                return null;
            try
            {
                var hwnd = _window.FindWindow();
                if (hwnd == 0 || !IsWindow(hwnd))
                {
                    DisposeSession();
                    return null;
                }

                if (IsIconic(hwnd))
                    return null;

                if (_gdiFallbackHwnd == hwnd)
                    return CaptureGdi(hwnd);
                _gdiFallbackHwnd = 0;

                if (_session is { } s && (s.Hwnd != hwnd || s.IsClosed || s.IsBroken))
                    DisposeSession();

                if (_session is null)
                {
                    try
                    {
                        if (!IsSupported)
                            throw new PlatformNotSupportedException("Windows.Graphics.Capture is not supported on this system.");
                        _session = new WgcSession(hwnd, _logger);
                        _logger.LogInformation("Windows.Graphics.Capture started for window 0x{Hwnd:X}", hwnd);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Windows.Graphics.Capture unavailable for window 0x{Hwnd:X}", hwnd);
                        if (!AllowGdiFallback)
                            return null;
                        _gdiFallbackHwnd = hwnd;
                        return CaptureGdi(hwnd);
                    }
                }

                var mat = _session.GetLatest(FirstFrameTimeout);
                if (mat is null)
                {
                    if (_session.IsBroken)
                        DisposeSession();
                    return null;
                }

                return new CapturedFrame(mat, DateTimeOffset.Now);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Window capture failed");
                DisposeSession();
                return null;
            }
        }
    }

    private CapturedFrame? CaptureGdi(nint hwnd)
    {
        var mat = GdiWindowCapture.CaptureClient(hwnd, usePrintWindow: true, ref _gdiLogged, _logger);
        return mat is null ? null : new CapturedFrame(mat, DateTimeOffset.Now);
    }

    private void DisposeSession()
    {
        if (_session is null)
            return;
        try
        {
            _session.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Disposing capture session failed");
        }

        _session = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            DisposeSession();
        }
    }

    /// <summary>One WGC capture session of one window.</summary>
    private sealed unsafe class WgcSession : IDisposable
    {
        private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
        private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        private static readonly Guid IID_IGraphicsCaptureSession3 = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");
        private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
        private static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
        private const DirectXPixelFormat PixelFormat = DirectXPixelFormat.B8G8R8A8UIntNormalized;

        private readonly ILogger _logger;
        private readonly object _frameLock = new();
        private readonly ManualResetEventSlim _firstFrame = new(false);
        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly IDirect3DDevice _winrtDevice;
        private readonly GraphicsCaptureItem _item;
        private readonly Direct3D11CaptureFramePool _pool;
        private readonly GraphicsCaptureSession _session;
        private SizeInt32 _poolSize;
        private Direct3D11CaptureFrame? _latest;
        private ID3D11Texture2D? _staging;
        private int _stagingW, _stagingH;
        private Mat? _cache;
        private volatile bool _closed;
        private bool _disposed;

        public WgcSession(nint hwnd, ILogger logger)
        {
            Hwnd = hwnd;
            _logger = logger;
            try
            {
                (_device, _context) = CreateDevice();
                _winrtDevice = CreateWinRtDevice(_device);
                _item = CreateItemForWindow(hwnd);
                _item.Closed += (_, _) => _closed = true;
                _poolSize = _item.Size;
                if (_poolSize.Width <= 0 || _poolSize.Height <= 0)
                    throw new InvalidOperationException("Capture item has an empty size.");
                _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, PixelFormat, 2, _poolSize);
                _pool.FrameArrived += OnFrameArrived;
                _session = _pool.CreateCaptureSession(_item);
                TryDisableCursor(_session);
                TryDisableBorder(_session);
                _session.StartCapture();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public nint Hwnd { get; }
        public bool IsClosed => _closed;
        public bool IsBroken { get; private set; }

        private static (ID3D11Device, ID3D11DeviceContext) CreateDevice()
        {
            FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
            var result = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels,
                out ID3D11Device? device, out ID3D11DeviceContext? context);
            if (result.Failure || device is null || context is null)
            {
                device?.Dispose();
                context?.Dispose();
                D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport, levels,
                    out device, out context).CheckError();
            }

            return (device!, context!);
        }

        private static IDirect3DDevice CreateWinRtDevice(ID3D11Device device)
        {
            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var inspectable));
            try
            {
                return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            }
            finally
            {
                Marshal.Release(inspectable);
            }
        }

        private static GraphicsCaptureItem CreateItemForWindow(nint hwnd)
        {
            using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(factory.ThisPtr, in IID_IGraphicsCaptureItemInterop, out var interop));
            nint itemPtr = 0;
            try
            {
                // IGraphicsCaptureItemInterop vtable: [3] CreateForWindow(HWND, REFIID, void**), [4] CreateForMonitor.
                var vtbl = *(nint**)interop;
                var createForWindow = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtbl[3];
                var iid = IID_IGraphicsCaptureItem;
                Marshal.ThrowExceptionForHR(createForWindow(interop, hwnd, &iid, &itemPtr));
                return GraphicsCaptureItem.FromAbi(itemPtr);
            }
            finally
            {
                Marshal.Release(interop);
                if (itemPtr != 0)
                    Marshal.Release(itemPtr);
            }
        }

        private void TryDisableCursor(GraphicsCaptureSession session)
        {
            try
            {
                session.IsCursorCaptureEnabled = false;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "IsCursorCaptureEnabled not supported");
            }
        }

        private void TryDisableBorder(GraphicsCaptureSession session)
        {
            // IGraphicsCaptureSession3 (Windows 11 / 20348+) is not in the 19041 projection; call through the vtable.
            try
            {
                var thisPtr = ((IWinRTObject)session).NativeObject.ThisPtr;
                if (Marshal.QueryInterface(thisPtr, in IID_IGraphicsCaptureSession3, out var s3) != 0 || s3 == 0)
                    return;
                try
                {
                    // IInspectable occupies slots 0..5; [6] get_IsBorderRequired, [7] put_IsBorderRequired(boolean).
                    var vtbl = *(nint**)s3;
                    var put = (delegate* unmanaged[Stdcall]<nint, byte, int>)vtbl[7];
                    var hr = put(s3, 0);
                    if (hr != 0)
                        _logger.LogDebug("IsBorderRequired=false failed: 0x{Hr:X8}", hr);
                }
                finally
                {
                    Marshal.Release(s3);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Disabling capture border failed");
            }
        }

        private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
        {
            try
            {
                var frame = sender.TryGetNextFrame();
                if (frame is null)
                    return;
                var size = frame.ContentSize;
                lock (_frameLock)
                {
                    if (_disposed)
                    {
                        frame.Dispose();
                        return;
                    }

                    _latest?.Dispose();
                    _latest = frame;
                    if (size.Width > 0 && size.Height > 0 && (size.Width != _poolSize.Width || size.Height != _poolSize.Height))
                    {
                        // Window was resized: recreate the pool buffers with the new size.
                        _poolSize = size;
                        sender.Recreate(_winrtDevice, PixelFormat, 2, size);
                    }
                }

                _firstFrame.Set();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "FrameArrived handler failed");
                IsBroken = true;
            }
        }

        /// <summary>Returns a BGR copy of the most recent frame (or of the last converted one if nothing new arrived).</summary>
        public Mat? GetLatest(TimeSpan firstFrameTimeout)
        {
            if (_cache is null && !_firstFrame.Wait(firstFrameTimeout))
                return null;

            Direct3D11CaptureFrame? frame;
            lock (_frameLock)
            {
                frame = _latest;
                _latest = null;
            }

            if (frame is not null)
            {
                using (frame)
                {
                    try
                    {
                        var converted = Convert(frame);
                        if (converted is not null)
                        {
                            _cache?.Dispose();
                            _cache = converted;
                        }
                    }
                    catch (Exception ex)
                    {
                        // Typically DXGI_ERROR_DEVICE_REMOVED; the owner recreates the session.
                        _logger.LogWarning(ex, "Converting captured frame failed");
                        IsBroken = true;
                        return null;
                    }
                }
            }

            return _cache?.Clone();
        }

        private Mat? Convert(Direct3D11CaptureFrame frame)
        {
            var content = frame.ContentSize;
            var surfacePtr = ((IWinRTObject)frame.Surface).NativeObject.ThisPtr;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(surfacePtr, in IID_IDirect3DDxgiInterfaceAccess, out var access));
            nint texPtr = 0;
            try
            {
                // IDirect3DDxgiInterfaceAccess vtable: [3] GetInterface(REFIID, void**).
                var vtbl = *(nint**)access;
                var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[3];
                var iid = IID_ID3D11Texture2D;
                Marshal.ThrowExceptionForHR(getInterface(access, &iid, &texPtr));
            }
            finally
            {
                Marshal.Release(access);
            }

            using var texture = new ID3D11Texture2D(texPtr); // takes ownership of the reference
            var desc = texture.Description;
            var texW = Math.Min((int)desc.Width, content.Width > 0 ? content.Width : (int)desc.Width);
            var texH = Math.Min((int)desc.Height, content.Height > 0 ? content.Height : (int)desc.Height);

            // Crop to the client area (the WGC frame contains the title bar / borders of windowed games).
            int left = 0, top = 0, right = texW, bottom = texH;
            if (TryGetClientCrop(Hwnd, out var crop))
            {
                left = Math.Clamp(crop.Left, 0, texW);
                top = Math.Clamp(crop.Top, 0, texH);
                right = Math.Clamp(crop.Right, left, texW);
                bottom = Math.Clamp(crop.Bottom, top, texH);
                if (right - left < 16 || bottom - top < 16)
                {
                    left = 0; top = 0; right = texW; bottom = texH;
                }
            }

            int w = right - left, h = bottom - top;
            if (w <= 0 || h <= 0)
                return null;

            EnsureStaging(w, h);
            _context.CopySubresourceRegion(_staging!, 0, 0, 0, 0, texture, 0, new Vortice.Mathematics.Box(left, top, 0, right, bottom, 1));
            var mapped = _context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                using var bgra = Mat.FromPixelData(h, w, MatType.CV_8UC4, mapped.DataPointer, (long)mapped.RowPitch);
                var bgr = new Mat();
                Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
                return bgr;
            }
            finally
            {
                _context.Unmap(_staging!, 0);
            }
        }

        private void EnsureStaging(int w, int h)
        {
            if (_staging is not null && _stagingW == w && _stagingH == h)
                return;
            _staging?.Dispose();
            var desc = new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            };
            _staging = _device.CreateTexture2D(desc);
            _stagingW = w;
            _stagingH = h;
        }

        public void Dispose()
        {
            lock (_frameLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _latest?.Dispose();
                _latest = null;
            }

            if (_pool is not null)
                _pool.FrameArrived -= OnFrameArrived;
            _session?.Dispose();
            _pool?.Dispose();
            _staging?.Dispose();
            _cache?.Dispose();
            (_winrtDevice as IDisposable)?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
            _firstFrame.Dispose();
        }
    }
}
