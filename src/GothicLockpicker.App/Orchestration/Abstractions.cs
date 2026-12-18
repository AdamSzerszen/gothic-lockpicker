using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Session;

namespace GothicLockpicker.App.Orchestration;

/// <summary>Game window checks needed before a manual start (wraps <c>GameWindow</c> + <c>ElevationInfo</c>).</summary>
public interface IGameEnvironment
{
    bool IsGameWindowFound();
    bool IsGameForeground();
    /// <summary>True when the game runs elevated while this app does not (simulated keys would be blocked by UIPI).</summary>
    bool IsInputLikelyBlocked();
}

/// <summary>Outcome of one session run, plus facts the <see cref="LockpickSession"/> result does not carry.</summary>
/// <param name="Result">The session result.</param>
/// <param name="InputBlocked">True when Windows rejected a simulated key press (UIPI, game runs as administrator).</param>
public sealed record SessionRunResult(SessionResult Result, bool InputBlocked = false);

/// <summary>Runs one <see cref="LockpickSession"/> with the given key bindings (real: screen + SendInput; tests: fakes).</summary>
public interface ISessionRunner
{
    /// <param name="bindings">Physical keys for this lock (settings in Manual mode, OCR-resolved in Auto mode).</param>
    /// <param name="progress">Called on the session thread for every <see cref="SessionEvent"/>.</param>
    /// <param name="ct">Cancellation (abort hotkey, mode switch).</param>
    Task<SessionRunResult> RunAsync(KeyBindingSet bindings, Action<SessionEvent> progress, CancellationToken ct);
}

/// <summary>Writes a debug snapshot (last frame + result JSON) after a failed session.</summary>
public interface IFailureSnapshotWriter
{
    /// <summary>Returns the path of the written snapshot (without extension), or null when nothing was written.</summary>
    string? TrySave(SessionResult result);

    /// <summary>Saves the last analysed frame + detection during a session (e.g. a suspect reading); null when nothing was written.</summary>
    string? TrySaveFrame(string label, string reason) => null;
}

/// <summary>High-level state shown by the UI.</summary>
public enum CoordinatorState
{
    /// <summary>Manual mode, nothing running.</summary>
    Idle,
    /// <summary>Manual start requested from the UI; waiting until the game window is brought to the front.</summary>
    WaitingForGameFocus,
    /// <summary>Auto mode, watching the screen for the minigame.</summary>
    Monitoring,
    /// <summary>A session is running.</summary>
    Running,
    /// <summary>Auto mode: the session finished; waiting for the minigame to close before re-arming.</summary>
    WaitingForClose,
    /// <summary>Auto mode, monitoring paused.</summary>
    Paused,
}

/// <summary>User-facing notices raised by the coordinator (the UI localizes them).</summary>
public enum CoordinatorNotice
{
    GameNotFound,
    BringGameToFront,
    InputLikelyBlocked,
    InputBlocked,
    AlreadyRunning,
    StartOnlyInManualMode,
    SnapshotSaved,
    Aborted,
}

public sealed class CoordinatorNoticeEventArgs(CoordinatorNotice notice, string? detail = null) : EventArgs
{
    public CoordinatorNotice Notice { get; } = notice;
    public string? Detail { get; } = detail;
}

/// <summary>Where the keys used for a session came from.</summary>
public enum KeySource
{
    Settings,
    Ocr,
    /// <summary>OCR, but some keys were missing and came from the settings.</summary>
    OcrWithFallback,
}

public sealed class KeysInUseEventArgs(KeyBindingSet bindings, KeySource source) : EventArgs
{
    public KeyBindingSet Bindings { get; } = bindings;
    public KeySource Source { get; } = source;
}

public sealed class SessionFinishedEventArgs(SessionResult result, OperatingMode mode, bool inputBlocked, string? snapshotPath) : EventArgs
{
    public SessionResult Result { get; } = result;
    public OperatingMode Mode { get; } = mode;
    public bool InputBlocked { get; } = inputBlocked;
    public string? SnapshotPath { get; } = snapshotPath;
}

/// <summary>Result of a manual start request.</summary>
public enum ManualStartResult
{
    Started,
    AlreadyRunning,
    WrongMode,
    GameNotFound,
    GameNotFocused,
}
