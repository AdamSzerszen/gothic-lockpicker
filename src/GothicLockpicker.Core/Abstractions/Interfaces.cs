namespace GothicLockpicker.Core.Abstractions;

/// <summary>Reads the minigame state from the screen (implemented by Vision; by LockSimulator in tests).</summary>
public interface IStateReader
{
    /// <summary>Single capture + detection.</summary>
    Task<DetectionResult> ReadOnceAsync(CancellationToken ct);

    /// <summary>Captures repeatedly until two consecutive readings agree (animation finished) or timeout; returns the last reading.</summary>
    Task<DetectionResult> ReadStableAsync(CancellationToken ct);
}

/// <summary>Sends logical game keys (implemented by Input over SendInput; by LockSimulator in tests).</summary>
public interface IInputSink
{
    /// <summary>Press and release the physical key bound to <paramref name="key"/>.</summary>
    /// <exception cref="GameNotFocusedException">The game window is not in the foreground.</exception>
    Task PressAsync(GameKey key, CancellationToken ct);
}

/// <summary>Resolves a key name as printed on screen / in settings ("W", "Left", "←", "Space", "Enter", "F5"...) to a physical key.
/// Implemented in Input (scan-code table); consumed by Vision's OCR key-hint reader.</summary>
public interface IKeyNameResolver
{
    bool TryResolve(string name, out KeyBinding binding);
}

/// <summary>Reads the on-screen control hints of the minigame (Auto mode).</summary>
public interface IKeyHintReader
{
    Task<KeyHints> ReadAsync(CancellationToken ct);
}

/// <summary>Background watcher that reports when the minigame panel appears / disappears (Auto mode).</summary>
public interface IMinigameWatcher : IDisposable
{
    /// <summary>Raised (on a background thread) when the panel has been visible for the configured number of stable frames.</summary>
    event EventHandler<DetectionResult>? MinigameAppeared;
    /// <summary>Raised (on a background thread) when the panel is no longer visible.</summary>
    event EventHandler? MinigameClosed;
    bool IsRunning { get; }
    void Start();
    void Stop();
}

/// <summary>Locates the game window and checks focus.</summary>
public interface IGameWindow
{
    /// <summary>Handle of the game's main window, or 0 if the game is not running.</summary>
    nint FindWindow();
    bool IsForeground();
}

public sealed class GameNotFocusedException() : InvalidOperationException("The game window is not in the foreground.");
