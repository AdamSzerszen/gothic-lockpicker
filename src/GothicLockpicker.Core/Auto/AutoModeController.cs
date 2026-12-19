using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GothicLockpicker.Core.Auto;

public enum AutoModeState
{
    /// <summary>Not monitoring.</summary>
    Paused,
    /// <summary>Monitoring; the next appearing minigame will be solved.</summary>
    Armed,
    /// <summary>A session is running.</summary>
    Running,
    /// <summary>A session finished; waiting for the minigame to close before re-arming (never retries the same lock).</summary>
    WaitingForClose,
}

/// <summary>Key bindings resolved for an automatic session.</summary>
public sealed class KeysResolvedEventArgs(KeyBindingSet bindings, KeyHints hints, bool usedFallback) : EventArgs
{
    /// <summary>Final bindings used for the session (fallback merged with recognised hints).</summary>
    public KeyBindingSet Bindings { get; } = bindings;
    /// <summary>Raw hints read from the screen.</summary>
    public KeyHints Hints { get; } = hints;
    /// <summary>True when at least one key came from the fallback bindings.</summary>
    public bool UsedFallback { get; } = usedFallback;
}

/// <summary>
/// Auto mode logic: watches for the minigame, reads the on-screen key hints, runs a session, and re-arms only after the
/// minigame has closed. Thread-safe; watcher events may arrive on any thread. Events are raised outside the internal lock,
/// on the thread that caused the change.
/// </summary>
public sealed class AutoModeController : IDisposable
{
    private readonly IMinigameWatcher _watcher;
    private readonly IKeyHintReader _hintReader;
    private readonly Func<KeyBindingSet> _fallbackBindings;
    private readonly Func<KeyBindingSet, CancellationToken, Task<SessionResult>> _runSession;
    private readonly ILogger _log;
    private readonly object _sync = new();

    private AutoModeState _state = AutoModeState.Paused;
    private CancellationTokenSource? _sessionCts;
    private Task? _sessionTask;
    private bool _minigameVisible;
    private bool _disposed;

    /// <param name="watcher">Minigame watcher (the controller starts/stops it).</param>
    /// <param name="hintReader">OCR of the control hints.</param>
    /// <param name="fallbackBindings">Bindings from settings, used for keys the hints do not provide.</param>
    /// <param name="runSession">Runs a real session with the given bindings (wired by the App).</param>
    /// <param name="logger">Optional logger.</param>
    public AutoModeController(
        IMinigameWatcher watcher,
        IKeyHintReader hintReader,
        Func<KeyBindingSet> fallbackBindings,
        Func<KeyBindingSet, CancellationToken, Task<SessionResult>> runSession,
        ILogger? logger = null)
    {
        _watcher = watcher ?? throw new ArgumentNullException(nameof(watcher));
        _hintReader = hintReader ?? throw new ArgumentNullException(nameof(hintReader));
        _fallbackBindings = fallbackBindings ?? throw new ArgumentNullException(nameof(fallbackBindings));
        _runSession = runSession ?? throw new ArgumentNullException(nameof(runSession));
        _log = logger ?? NullLogger.Instance;
        _watcher.MinigameAppeared += OnMinigameAppeared;
        _watcher.MinigameClosed += OnMinigameClosed;
    }

    /// <summary>Hints below this confidence are logged as unreliable (they are still merged, missing keys use the fallback).</summary>
    public double MinHintConfidence { get; init; } = 0.6;

    /// <summary>When true, low-confidence hints are ignored completely and only the fallback bindings are used.</summary>
    public bool IgnoreLowConfidenceHints { get; init; }

    public AutoModeState State { get { lock (_sync) return _state; } }

    /// <summary>The running (or last) session task, for awaiting in tests/shutdown; null if none was started.</summary>
    public Task? SessionTask { get { lock (_sync) return _sessionTask; } }

    public event EventHandler<AutoModeState>? StateChanged;
    public event EventHandler<KeysResolvedEventArgs>? KeysResolved;
    public event EventHandler<SessionResult>? SessionCompleted;

    /// <summary>Starts monitoring (Paused -> Armed). No effect in other states.</summary>
    public void Start()
    {
        bool changed;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            changed = _state == AutoModeState.Paused;
            if (changed) _state = AutoModeState.Armed;
        }
        if (!changed) return;
        _log.LogInformation("Auto mode armed.");
        if (!_watcher.IsRunning) _watcher.Start();
        RaiseStateChanged(AutoModeState.Armed);
    }

    /// <summary>Pauses monitoring; a running session is cancelled.</summary>
    public void Stop() => Pause("Auto mode paused.");

    /// <summary>Abort hotkey: cancels a running session and pauses monitoring.</summary>
    public void Abort() => Pause("Auto mode aborted.");

    private void Pause(string reason)
    {
        CancellationTokenSource? cts;
        bool changed;
        lock (_sync)
        {
            changed = _state != AutoModeState.Paused;
            _state = AutoModeState.Paused;
            cts = _sessionCts;
        }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        if (_watcher.IsRunning) _watcher.Stop();
        if (!changed) return;
        _log.LogInformation("{Reason}", reason);
        RaiseStateChanged(AutoModeState.Paused);
    }

    private void OnMinigameAppeared(object? sender, DetectionResult detection)
    {
        CancellationTokenSource cts;
        Task<Task> starter;
        lock (_sync)
        {
            _minigameVisible = true;
            if (_disposed || _state != AutoModeState.Armed)
            {
                _log.LogDebug("Minigame appeared while {State}; ignored.", _state);
                return;
            }
            _state = AutoModeState.Running;
            cts = new CancellationTokenSource();
            _sessionCts = cts;
            // Created cold so that StateChanged(Running) is raised before the session can finish.
            starter = new Task<Task>(() => RunAsync(cts));
            _sessionTask = starter.Unwrap();
        }
        _log.LogInformation("Minigame appeared ({Plates} plates); starting automatic session.", detection.PlateCount);
        RaiseStateChanged(AutoModeState.Running);
        starter.Start(TaskScheduler.Default);
    }

    private void OnMinigameClosed(object? sender, EventArgs e)
    {
        bool rearmed;
        lock (_sync)
        {
            _minigameVisible = false;
            rearmed = _state == AutoModeState.WaitingForClose;
            if (rearmed) _state = AutoModeState.Armed;
        }
        if (!rearmed) return;
        _log.LogInformation("Minigame closed; auto mode re-armed.");
        RaiseStateChanged(AutoModeState.Armed);
    }

    private async Task RunAsync(CancellationTokenSource cts)
    {
        var ct = cts.Token;
        SessionResult result;
        try
        {
            var bindings = await ResolveBindingsAsync(ct).ConfigureAwait(false);
            result = await _runSession(bindings, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = new SessionResult(SessionOutcome.Aborted, "Aborted by the user.", null, 0, TimeSpan.Zero);
        }
        catch (GameNotFocusedException e)
        {
            result = new SessionResult(SessionOutcome.GameNotFocused, e.Message, null, 0, TimeSpan.Zero);
        }
        catch (Exception e)
        {
            _log.LogError(e, "Automatic session failed.");
            result = new SessionResult(SessionOutcome.Failed, $"Unexpected error: {e.Message}", null, 0, TimeSpan.Zero);
        }

        AutoModeState? newState = null;
        lock (_sync)
        {
            if (ReferenceEquals(_sessionCts, cts)) _sessionCts = null;
            if (_state == AutoModeState.Running)
            {
                // Never retry the same lock: re-arm only once the minigame has closed.
                newState = _minigameVisible ? AutoModeState.WaitingForClose : AutoModeState.Armed;
                _state = newState.Value;
            }
        }
        cts.Dispose();
        _log.LogInformation("Automatic session finished: {Result}.", result);
        try { SessionCompleted?.Invoke(this, result); }
        catch (Exception e) { _log.LogWarning(e, "SessionCompleted handler threw."); }
        if (newState is { } s) RaiseStateChanged(s);
    }

    private async Task<KeyBindingSet> ResolveBindingsAsync(CancellationToken ct)
    {
        var fallback = _fallbackBindings();
        KeyHints hints;
        try
        {
            hints = await _hintReader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Reading the key hints failed; using the configured key bindings.");
            hints = KeyHints.Empty;
        }

        var lowConfidence = hints.Confidence < MinHintConfidence;
        var contradictory = false;
        KeyBindingSet bindings;
        if (lowConfidence && IgnoreLowConfidenceHints)
        {
            _log.LogWarning("Key hints have low confidence ({Confidence:0.00}); ignoring them and using the configured bindings. OCR: {Raw}", hints.Confidence, hints.RawText);
            bindings = fallback;
        }
        else
        {
            if (lowConfidence && hints.Keys.Count > 0)
                _log.LogWarning("Key hints have low confidence ({Confidence:0.00}); using them anyway. OCR: {Raw}", hints.Confidence, hints.RawText);
            if (!hints.IsComplete)
            {
                var missing = new[] { GameKey.SelectUp, GameKey.SelectDown, GameKey.MoveLeft, GameKey.MoveRight }.Where(k => !hints.Keys.ContainsKey(k));
                _log.LogWarning("Key hints incomplete; using configured bindings for: {Missing}. OCR: {Raw}", string.Join(", ", missing), hints.RawText);
            }
            bindings = fallback.MergedWith(hints);
            if (bindings.HasDuplicateKeys && !fallback.HasDuplicateKeys)
            {
                // E.g. an unreadable "W/S" made the label "Select" take the A/D of the next hint.
                _log.LogWarning("Key hints contradict each other or the configured bindings (one key for two actions); using the configured bindings. OCR: {Raw}", hints.RawText);
                bindings = fallback;
                contradictory = true;
            }
        }

        var usedFallback = contradictory || (lowConfidence && IgnoreLowConfidenceHints) || !hints.IsComplete || !hints.Keys.ContainsKey(GameKey.ResetLock);
        _log.LogInformation("Keys: up={Up} down={Down} left={Left} right={Right} reset={Reset}.",
            bindings.SelectUp, bindings.SelectDown, bindings.MoveLeft, bindings.MoveRight, bindings.ResetLock);
        try { KeysResolved?.Invoke(this, new KeysResolvedEventArgs(bindings, hints, usedFallback)); }
        catch (Exception e) { _log.LogWarning(e, "KeysResolved handler threw."); }
        return bindings;
    }

    private void RaiseStateChanged(AutoModeState state)
    {
        try { StateChanged?.Invoke(this, state); }
        catch (Exception e) { _log.LogWarning(e, "StateChanged handler threw."); }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _state = AutoModeState.Paused;
            cts = _sessionCts;
        }
        _watcher.MinigameAppeared -= OnMinigameAppeared;
        _watcher.MinigameClosed -= OnMinigameClosed;
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        if (_watcher.IsRunning) _watcher.Stop();
    }
}
