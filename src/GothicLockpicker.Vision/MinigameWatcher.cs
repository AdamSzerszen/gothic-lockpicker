using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Detection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GothicLockpicker.Vision;

/// <summary>
/// Background watcher (Auto mode): every <see cref="AppSettings.AutoPollIntervalMs"/> runs the cheap
/// <see cref="ILockDetector.IsPanelVisible"/>; after <see cref="AppSettings.AutoStableFrames"/> consecutive visible frames
/// it runs a full detection and raises <see cref="MinigameAppeared"/>; after <see cref="CloseAfterInvisibleFrames"/>
/// consecutive invisible frames it raises <see cref="MinigameClosed"/>. Exceptions are logged, never thrown.
/// </summary>
public sealed class MinigameWatcher : IMinigameWatcher
{
    [ThreadStatic]
    private static bool t_inCallback;

    private readonly IFrameSource _source;
    private readonly ILockDetector _detector;
    private readonly AppSettings _settings;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly object _tickLock = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _visibleCount;
    private int _invisibleCount;
    private volatile bool _shown;
    private bool _disposed;

    public MinigameWatcher(IFrameSource source, ILockDetector detector, AppSettings settings, ILogger<MinigameWatcher>? logger = null)
    {
        _source = source;
        _detector = detector;
        _settings = settings;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    public event EventHandler<DetectionResult>? MinigameAppeared;
    public event EventHandler? MinigameClosed;

    /// <summary>Consecutive invisible frames before <see cref="MinigameClosed"/> is raised.</summary>
    public int CloseAfterInvisibleFrames { get; init; } = 3;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
                return _loop is { IsCompleted: false };
        }
    }

    /// <summary>True between <see cref="MinigameAppeared"/> and <see cref="MinigameClosed"/>.</summary>
    public bool IsMinigameShown => _shown;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loop is { IsCompleted: false })
                return;
            ResetState();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => RunAsync(ct), CancellationToken.None);
            _logger.LogInformation("Minigame watcher started (source {Source})", _source.Name);
        }
    }

    public void Stop()
    {
        Task? loop;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            loop = _loop;
            cts = _cts;
            _loop = null;
            _cts = null;
        }

        if (cts is null)
            return;
        cts.Cancel();
        // Do not wait when Stop() is called from one of our own event handlers (would deadlock).
        if (!t_inCallback && loop is not null)
        {
            try
            {
                loop.Wait(TimeSpan.FromSeconds(3));
            }
            catch (Exception)
            {
                // Loop exceptions are already logged.
            }
        }

        cts.Dispose();
        _logger.LogInformation("Minigame watcher stopped");
    }

    /// <summary>Forget the current state: if the panel is still visible, <see cref="MinigameAppeared"/> will be raised again.</summary>
    public void Reset()
    {
        lock (_tickLock)
            ResetState();
    }

    private void ResetState()
    {
        _visibleCount = 0;
        _invisibleCount = 0;
        _shown = false;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Watcher tick failed");
            }

            try
            {
                await Task.Delay(Math.Max(10, _settings.AutoPollIntervalMs), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>One polling step (public for tests / manual stepping).</summary>
    public void Tick()
    {
        DetectionResult? appeared = null;
        var closed = false;
        lock (_tickLock)
        {
            using var frame = SafeCapture();
            var visible = frame is not null && _detector.IsPanelVisible(frame.Image);
            if (!_shown)
            {
                if (visible)
                {
                    _visibleCount++;
                    if (_visibleCount >= Math.Max(1, _settings.AutoStableFrames))
                    {
                        var result = _detector.Detect(frame!.Image);
                        if (result.MinigameVisible)
                        {
                            _shown = true;
                            _invisibleCount = 0;
                            appeared = result;
                        }
                        else
                        {
                            _logger.LogDebug("Panel looks visible but full detection failed: {Diag}", result.Diagnostics);
                        }
                    }
                }
                else
                {
                    _visibleCount = 0;
                }
            }
            else
            {
                if (visible)
                {
                    _invisibleCount = 0;
                }
                else if (++_invisibleCount >= Math.Max(1, CloseAfterInvisibleFrames))
                {
                    _shown = false;
                    _visibleCount = 0;
                    _invisibleCount = 0;
                    closed = true;
                }
            }
        }

        if (appeared is not null)
        {
            _logger.LogInformation("Minigame appeared: {Diag}", appeared.Diagnostics);
            Raise(() => MinigameAppeared?.Invoke(this, appeared));
        }

        if (closed)
        {
            _logger.LogInformation("Minigame closed");
            Raise(() => MinigameClosed?.Invoke(this, EventArgs.Empty));
        }
    }

    private CapturedFrame? SafeCapture()
    {
        try
        {
            return _source.TryCapture();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Capture failed");
            return null;
        }
    }

    private void Raise(Action raise)
    {
        t_inCallback = true;
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watcher event handler failed");
        }
        finally
        {
            t_inCallback = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        Stop();
        _disposed = true;
    }
}
