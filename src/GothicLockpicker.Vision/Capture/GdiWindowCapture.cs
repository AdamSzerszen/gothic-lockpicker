using GothicLockpicker.Core.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;
using static GothicLockpicker.Vision.Capture.NativeMethods;

namespace GothicLockpicker.Vision.Capture;

/// <summary>
/// Fallback capture of the game window's client area using PrintWindow(PW_CLIENTONLY | PW_RENDERFULLCONTENT),
/// falling back to BitBlt from the window DC. Slower than Windows.Graphics.Capture but works on older systems.
/// Note: PrintWindow may return black frames for some exclusive-fullscreen DirectX games.
/// </summary>
public sealed class GdiWindowCapture : IFrameSource
{
    private readonly object _gate = new();
    private readonly IGameWindow _window;
    private readonly ILogger _logger;
    private bool _printWindowFailedLogged;

    public GdiWindowCapture(IGameWindow window, ILogger<GdiWindowCapture>? logger = null)
    {
        _window = window;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    public string Name => "gdi";

    /// <summary>Use PrintWindow (true, default) or only BitBlt of the window DC.</summary>
    public bool UsePrintWindow { get; init; } = true;

    public CapturedFrame? TryCapture()
    {
        lock (_gate)
        {
            try
            {
                var hwnd = _window.FindWindow();
                if (hwnd == 0 || !IsWindow(hwnd) || IsIconic(hwnd))
                    return null;
                var mat = CaptureClient(hwnd, UsePrintWindow, ref _printWindowFailedLogged, _logger);
                return mat is null ? null : new CapturedFrame(mat, DateTimeOffset.Now);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "GDI capture failed");
                return null;
            }
        }
    }

    internal static Mat? CaptureClient(nint hwnd, bool usePrintWindow, ref bool printWindowFailedLogged, ILogger logger)
    {
        var size = WithPhysicalDpi(() => GetClientRect(hwnd, out var r) ? (r.Width, r.Height) : (0, 0));
        int w = size.Item1, h = size.Item2;
        if (w <= 0 || h <= 0)
            return null;

        nint windowDc = 0, memDc = 0, bitmap = 0, old = 0;
        try
        {
            windowDc = GetDC(hwnd);
            if (windowDc == 0)
                return null;
            memDc = CreateCompatibleDC(windowDc);
            var bmi = new BITMAPINFOHEADER
            {
                biSize = System.Runtime.InteropServices.Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h, // top-down
                biPlanes = 1,
                biBitCount = 32,
            };
            bitmap = CreateDIBSection(memDc, ref bmi, 0, out var bits, 0, 0);
            if (bitmap == 0 || bits == 0)
                return null;
            old = SelectObject(memDc, bitmap);

            var ok = false;
            if (usePrintWindow)
            {
                ok = PrintWindow(hwnd, memDc, PW_CLIENTONLY | PW_RENDERFULLCONTENT);
                if (!ok && !printWindowFailedLogged)
                {
                    printWindowFailedLogged = true;
                    logger.LogInformation("PrintWindow failed, using BitBlt");
                }
            }

            if (!ok)
                ok = BitBlt(memDc, 0, 0, w, h, windowDc, 0, 0, SRCCOPY | CAPTUREBLT);
            if (!ok)
                return null;
            GdiFlush();

            using var bgra = Mat.FromPixelData(h, w, MatType.CV_8UC4, bits, w * 4);
            var bgr = new Mat();
            Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
            return bgr;
        }
        finally
        {
            if (old != 0)
                SelectObject(memDc, old);
            if (bitmap != 0)
                DeleteObject(bitmap);
            if (memDc != 0)
                DeleteDC(memDc);
            if (windowDc != 0)
                ReleaseDC(hwnd, windowDc);
        }
    }

    public void Dispose()
    {
    }
}
