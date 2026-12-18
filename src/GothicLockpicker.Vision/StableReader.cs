using System.Diagnostics;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Detection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace GothicLockpicker.Vision;

/// <summary>Raised after each analysed frame (debug overlay, failure snapshots).</summary>
public sealed class FrameAnalyzedEventArgs(Mat frame, DetectionResult result, DateTimeOffset timestamp) : EventArgs
{
    /// <summary>The analysed BGR frame. Valid only during the event handler; Clone() it to keep it.</summary>
    public Mat Frame { get; } = frame;
    public DetectionResult Result { get; } = result;
    public DateTimeOffset Timestamp { get; } = timestamp;
}

/// <summary>
/// <see cref="IStateReader"/> over a frame source and <see cref="ILockDetector"/>. <see cref="ReadStableAsync"/> polls every
/// <see cref="AppSettings.StableReadIntervalMs"/> until two consecutive readings agree (<see cref="DetectionResult.SameStateAs"/>)
/// or <see cref="AppSettings.StableReadTimeoutMs"/> elapses. Settings are read on every call, so live changes apply.
/// Readings that fail while <see cref="ILockDetector.IsPanelVisible"/> is true (animation frames) are never accepted
/// as stable; on timeout the last reading is returned.
/// </summary>
public sealed class StableReader : IStateReader, IDisposable
{
    private readonly IFrameSource _source;
    private readonly ILockDetector _detector;
    private readonly AppSettings _settings;
    private readonly ILogger _logger;
    private readonly object _lastLock = new();
    private CapturedFrame? _lastFrame;
    private DetectionResult? _lastResult;

    public StableReader(IFrameSource source, ILockDetector detector, AppSettings settings, ILogger<StableReader>? logger = null)
    {
        _source = source;
        _detector = detector;
        _settings = settings;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>Raised (on a thread-pool thread) after every analysed frame.</summary>
    public event EventHandler<FrameAnalyzedEventArgs>? FrameAnalyzed;

    public DetectionResult? LastResult
    {
        get
        {
            lock (_lastLock)
                return _lastResult;
        }
    }

    /// <summary>Copy of the last analysed frame (caller disposes), or null. Useful for failure snapshots.</summary>
    public Mat? GetLastFrameCopy()
    {
        lock (_lastLock)
            return _lastFrame?.Image.Clone();
    }

    public async Task<DetectionResult> ReadOnceAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (result, _) = await Task.Run(ReadOnceCore, ct).ConfigureAwait(false);
        return result;
    }

    public async Task<DetectionResult> ReadStableAsync(CancellationToken ct)
    {
        var timeout = TimeSpan.FromMilliseconds(Math.Max(0, _settings.StableReadTimeoutMs));
        var interval = TimeSpan.FromMilliseconds(Math.Max(1, _settings.StableReadIntervalMs));
        var sw = Stopwatch.StartNew();
        DetectionResult? previous = null;
        var reads = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (current, transient) = await Task.Run(ReadOnceCore, ct).ConfigureAwait(false);
            reads++;
            // A transient reading (lock screen shown but the state could not be read, e.g. a pin blurred during a
            // slide animation) never counts as settled.
            if (!transient && previous is not null && current.SameStateAs(previous))
                return current;
            if (sw.Elapsed >= timeout)
            {
                _logger.LogDebug("Stable read timed out after {Reads} reads ({Ms} ms)", reads, sw.ElapsedMilliseconds);
                return current;
            }

            previous = transient ? null : current;
            await Task.Delay(interval, ct).ConfigureAwait(false);
        }
    }

    /// <returns>The reading, and whether it is transient: not readable although the lock screen's UI is visible.</returns>
    private (DetectionResult Result, bool Transient) ReadOnceCore()
    {
        CapturedFrame? frame = null;
        try
        {
            frame = _source.TryCapture();
            if (frame is null)
            {
                var none = DetectionResult.NotVisible("no frame (game window not found, minimized or capture failed)");
                lock (_lastLock)
                    _lastResult = none;
                return (none, false);
            }

            var result = _detector.Detect(frame.Image);
            var transient = !result.MinigameVisible && _detector.IsPanelVisible(frame.Image);
            var handler = FrameAnalyzed;
            if (handler is not null)
            {
                try
                {
                    handler(this, new FrameAnalyzedEventArgs(frame.Image, result, frame.Timestamp));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "FrameAnalyzed handler failed");
                }
            }

            lock (_lastLock)
            {
                _lastFrame?.Dispose();
                _lastFrame = frame;
                _lastResult = result;
            }

            frame = null; // ownership moved to _lastFrame
            return (result, transient);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reading state failed");
            return (DetectionResult.NotVisible($"error: {ex.Message}"), false);
        }
        finally
        {
            frame?.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_lastLock)
        {
            _lastFrame?.Dispose();
            _lastFrame = null;
        }
    }
}
