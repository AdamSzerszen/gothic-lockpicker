using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Auto;
using GothicLockpicker.Core.Session;
using GothicLockpicker.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GothicLockpicker.App.Orchestration;

/// <summary>
/// Orchestrates the two operating modes:
/// <list type="bullet">
/// <item>Manual: <see cref="StartManual"/> (start hotkey / Start button) runs one session with the configured key bindings.</item>
/// <item>Auto: an <see cref="AutoModeController"/> watches for the minigame, resolves the keys by OCR and runs a session per lock.</item>
/// </list>
/// <see cref="Abort"/> cancels a running session in both modes and, in Auto mode, pauses monitoring.
/// Thread-safe; events are raised on arbitrary threads (the UI marshals them).
/// </summary>
public sealed class ModeCoordinator : IDisposable
{
    private static readonly TimeSpan FocusPollInterval = TimeSpan.FromMilliseconds(100);

    private readonly AppSettings _settings;
    private readonly IGameEnvironment _game;
    private readonly ISessionRunner _runner;
    private readonly IFailureSnapshotWriter? _snapshots;
    private readonly ILogger _log;
    private readonly AutoModeController _auto;
    private readonly object _sync = new();

    private OperatingMode _mode;
    private bool _initialized;
    private bool _disposed;
    private CancellationTokenSource? _manualCts;
    private Task? _manualTask;
    private bool _waitingForFocus;

    public ModeCoordinator(
        AppSettings settings,
        IGameEnvironment game,
        ISessionRunner runner,
        IMinigameWatcher watcher,
        IKeyHintReader hintReader,
        IFailureSnapshotWriter? snapshots = null,
        ILoggerFactory? loggerFactory = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _game = game ?? throw new ArgumentNullException(nameof(game));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _snapshots = snapshots;
        loggerFactory ??= NullLoggerFactory.Instance;
        _log = loggerFactory.CreateLogger<ModeCoordinator>();
        _mode = settings.Mode;

        _auto = new AutoModeController(
            watcher,
            hintReader,
            () => _settings.Bindings,
            (bindings, ct) => ExecuteSessionAsync(bindings, OperatingMode.Auto, ct),
            loggerFactory.CreateLogger<AutoModeController>());
        _auto.StateChanged += (_, _) => RaiseStateChanged();
        _auto.KeysResolved += (_, e) =>
            KeysInUse?.Invoke(this, new KeysInUseEventArgs(e.Bindings, e.UsedFallback ? KeySource.OcrWithFallback : KeySource.Ocr));
    }

    /// <summary>Mode, state or running flag changed.</summary>
    public event EventHandler? StateChanged;
    /// <summary>Progress of the running session (raised on the session thread).</summary>
    public event EventHandler<SessionEvent>? Progress;
    public event EventHandler<OperatingMode>? SessionStarted;
    public event EventHandler<SessionFinishedEventArgs>? SessionFinished;
    public event EventHandler<KeysInUseEventArgs>? KeysInUse;
    public event EventHandler<CoordinatorNoticeEventArgs>? Notice;

    public OperatingMode Mode { get { lock (_sync) return _mode; } }

    public CoordinatorState State
    {
        get
        {
            lock (_sync)
            {
                if (_mode == OperatingMode.Manual)
                {
                    if (_waitingForFocus) return CoordinatorState.WaitingForGameFocus;
                    return _manualTask is not null ? CoordinatorState.Running : CoordinatorState.Idle;
                }
            }

            return _auto.State switch
            {
                AutoModeState.Armed => CoordinatorState.Monitoring,
                AutoModeState.Running => CoordinatorState.Running,
                AutoModeState.WaitingForClose => CoordinatorState.WaitingForClose,
                _ => CoordinatorState.Paused,
            };
        }
    }

    /// <summary>True while a session (or a pending manual start) is active in either mode.</summary>
    public bool IsSessionRunning
    {
        get
        {
            lock (_sync)
                if (_manualTask is not null) return true;
            return _auto.State == AutoModeState.Running;
        }
    }

    /// <summary>The running manual session task (tests / shutdown).</summary>
    public Task? ManualSessionTask { get { lock (_sync) return _manualTask; } }

    /// <summary>The running (or last) automatic session task (tests / shutdown).</summary>
    public Task? AutoSessionTask => _auto.SessionTask;

    /// <summary>Applies <see cref="AppSettings.Mode"/>: in Auto mode monitoring starts.</summary>
    public void Initialize()
    {
        OperatingMode mode;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized) return;
            _initialized = true;
            mode = _mode = _settings.Mode;
        }
        _log.LogInformation("Starting in {Mode} mode.", mode);
        if (mode == OperatingMode.Auto) _auto.Start();
        RaiseStateChanged();
    }

    /// <summary>Switches the operating mode (also stored in the settings). Stops/starts monitoring and cancels a running session.</summary>
    public void SetMode(OperatingMode mode)
    {
        CancellationTokenSource? manualCts = null;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _settings.Mode = mode;
            if (_mode == mode && _initialized) return;
            _mode = mode;
            _initialized = true;
            if (mode == OperatingMode.Auto) manualCts = _manualCts;
        }

        _log.LogInformation("Mode switched to {Mode}.", mode);
        if (mode == OperatingMode.Auto)
        {
            Cancel(manualCts);
            _auto.Start();
        }
        else
        {
            _auto.Stop();
        }
        RaiseStateChanged();
    }

    /// <summary>
    /// Manual start (start hotkey or Start button). Ignored while a session is running.
    /// </summary>
    /// <param name="waitForForeground">
    /// Null (hotkey): the game must already be in the foreground. Otherwise (Start button in this window) the start waits
    /// up to this long for the user to switch to the game.
    /// </param>
    public ManualStartResult StartManual(TimeSpan? waitForForeground = null)
    {
        ManualStartResult result;
        CoordinatorNotice? notice = null;
        var warnBlocked = false;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mode != OperatingMode.Manual)
            {
                result = ManualStartResult.WrongMode;
                notice = CoordinatorNotice.StartOnlyInManualMode;
            }
            else if (_manualTask is not null)
            {
                _log.LogInformation("Start ignored: a session is already running.");
                result = ManualStartResult.AlreadyRunning;
            }
            else if (!_game.IsGameWindowFound())
            {
                result = ManualStartResult.GameNotFound;
                notice = CoordinatorNotice.GameNotFound;
            }
            else
            {
                var foreground = _game.IsGameForeground();
                if (!foreground && waitForForeground is null)
                {
                    result = ManualStartResult.GameNotFocused;
                    notice = CoordinatorNotice.BringGameToFront;
                }
                else
                {
                    warnBlocked = _game.IsInputLikelyBlocked();
                    var cts = new CancellationTokenSource();
                    _manualCts = cts;
                    _waitingForFocus = !foreground;
                    var wait = foreground ? TimeSpan.Zero : waitForForeground!.Value;
                    // Created cold so the task field is set before the session can complete.
                    var starter = new Task<Task>(() => RunManualAsync(cts, wait));
                    _manualTask = starter.Unwrap();
                    starter.Start(TaskScheduler.Default);
                    result = ManualStartResult.Started;
                }
            }
        }

        if (notice is { } n) RaiseNotice(n);
        if (warnBlocked) RaiseNotice(CoordinatorNotice.InputLikelyBlocked);
        if (result == ManualStartResult.Started) RaiseStateChanged();
        return result;
    }

    /// <summary>Abort hotkey / button: cancels a running session; in Auto mode also pauses monitoring.</summary>
    public void Abort()
    {
        CancellationTokenSource? cts;
        OperatingMode mode;
        lock (_sync)
        {
            if (_disposed) return;
            cts = _manualCts;
            mode = _mode;
        }
        var wasRunning = cts is not null || _auto.State == AutoModeState.Running;
        Cancel(cts);
        if (mode == OperatingMode.Auto) _auto.Abort();
        _log.LogInformation("Abort requested ({Mode} mode, session running: {Running}).", mode, wasRunning);
        if (wasRunning) RaiseNotice(CoordinatorNotice.Aborted);
        RaiseStateChanged();
    }

    /// <summary>Auto mode: pause monitoring (cancels a running session).</summary>
    public void PauseMonitoring()
    {
        if (Mode != OperatingMode.Auto) return;
        _auto.Stop();
    }

    /// <summary>Auto mode: resume monitoring.</summary>
    public void ResumeMonitoring()
    {
        if (Mode != OperatingMode.Auto) return;
        _auto.Start();
    }

    /// <summary>Auto mode: toggles between monitoring and paused.</summary>
    public void TogglePause()
    {
        if (Mode != OperatingMode.Auto) return;
        if (_auto.State == AutoModeState.Paused) _auto.Start();
        else _auto.Stop();
    }

    /// <summary>Cancels everything and waits (bounded) for running sessions to finish, so keys are released.</summary>
    public async Task ShutdownAsync(TimeSpan timeout)
    {
        Task? manual;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            manual = _manualTask;
            cts = _manualCts;
        }
        Cancel(cts);
        _auto.Stop();
        var tasks = new[] { manual, _auto.SessionTask }.Where(t => t is { IsCompleted: false }).Cast<Task>().ToArray();
        if (tasks.Length == 0) return;
        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Sessions did not finish cleanly during shutdown.");
        }
    }

    private async Task RunManualAsync(CancellationTokenSource cts, TimeSpan waitForForeground)
    {
        var ct = cts.Token;
        try
        {
            if (waitForForeground > TimeSpan.Zero && !await WaitForForegroundAsync(waitForForeground, ct).ConfigureAwait(false))
            {
                if (!ct.IsCancellationRequested) RaiseNotice(CoordinatorNotice.BringGameToFront);
                return;
            }

            lock (_sync) _waitingForFocus = false;
            RaiseStateChanged();
            var bindings = _settings.Bindings;
            KeysInUse?.Invoke(this, new KeysInUseEventArgs(bindings, KeySource.Settings));
            await ExecuteSessionAsync(bindings, OperatingMode.Manual, ct).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // ExecuteSessionAsync does not throw; this only guards event handlers.
            _log.LogError(e, "Manual session failed.");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_manualCts, cts))
                {
                    _manualCts = null;
                    _manualTask = null;
                    _waitingForFocus = false;
                }
            }
            cts.Dispose();
            RaiseStateChanged();
        }
    }

    private async Task<bool> WaitForForegroundAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!ct.IsCancellationRequested)
        {
            if (_game.IsGameForeground()) return true;
            if (DateTime.UtcNow >= deadline) return false;
            try { await Task.Delay(FocusPollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
        return false;
    }

    /// <summary>Runs one session, post-processes the result (notices, snapshot) and raises <see cref="SessionFinished"/>. Never throws.</summary>
    private async Task<SessionResult> ExecuteSessionAsync(KeyBindingSet bindings, OperatingMode mode, CancellationToken ct)
    {
        try { SessionStarted?.Invoke(this, mode); }
        catch (Exception e) { _log.LogWarning(e, "SessionStarted handler threw."); }

        SessionRunResult run;
        try
        {
            run = await _runner.RunAsync(bindings, OnProgress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run = new SessionRunResult(new SessionResult(SessionOutcome.Aborted, "Aborted by the user.", null, 0, TimeSpan.Zero));
        }
        catch (InputBlockedException e)
        {
            run = new SessionRunResult(new SessionResult(SessionOutcome.Failed, e.Message, null, 0, TimeSpan.Zero), InputBlocked: true);
        }
        catch (GameNotFocusedException e)
        {
            run = new SessionRunResult(new SessionResult(SessionOutcome.GameNotFocused, e.Message, null, 0, TimeSpan.Zero));
        }
        catch (Exception e)
        {
            _log.LogError(e, "Session runner failed.");
            run = new SessionRunResult(new SessionResult(SessionOutcome.Failed, $"Unexpected error: {e.Message}", null, 0, TimeSpan.Zero));
        }

        var result = run.Result;
        if (run.InputBlocked) RaiseNotice(CoordinatorNotice.InputBlocked);
        else if (result.Outcome == SessionOutcome.GameNotFocused) RaiseNotice(CoordinatorNotice.BringGameToFront);

        string? snapshot = null;
        if (_settings.SaveFailureSnapshots && _snapshots is not null && ShouldSnapshot(result.Outcome))
        {
            try
            {
                snapshot = _snapshots.TrySave(result);
                if (snapshot is not null) RaiseNotice(CoordinatorNotice.SnapshotSaved, snapshot);
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "Saving the failure snapshot failed.");
            }
        }

        try { SessionFinished?.Invoke(this, new SessionFinishedEventArgs(result, mode, run.InputBlocked, snapshot)); }
        catch (Exception e) { _log.LogWarning(e, "SessionFinished handler threw."); }
        return result;
    }

    /// <summary>Snapshots are useful for detection / solving problems, not for user actions.</summary>
    internal static bool ShouldSnapshot(SessionOutcome outcome) =>
        outcome is not (SessionOutcome.Solved or SessionOutcome.Aborted or SessionOutcome.GameNotFocused);

    private void OnProgress(SessionEvent e)
    {
        try { Progress?.Invoke(this, e); }
        catch (Exception ex) { _log.LogWarning(ex, "Progress handler threw."); }
    }

    private static void Cancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception e) { _log.LogWarning(e, "StateChanged handler threw."); }
    }

    private void RaiseNotice(CoordinatorNotice notice, string? detail = null)
    {
        _log.LogInformation("Notice: {Notice} {Detail}", notice, detail);
        try { Notice?.Invoke(this, new CoordinatorNoticeEventArgs(notice, detail)); }
        catch (Exception e) { _log.LogWarning(e, "Notice handler threw."); }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _manualCts;
        }
        Cancel(cts);
        _auto.Dispose();
    }
}
