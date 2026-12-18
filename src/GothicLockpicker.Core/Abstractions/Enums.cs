namespace GothicLockpicker.Core.Abstractions;

/// <summary>Horizontal direction of a plate move. Numeric value is the position delta of the moved plate.</summary>
public enum Direction
{
    Left = -1,
    Right = 1,
}

/// <summary>Logical in-game action of the lockpicking minigame. Mapped to a physical key by a <see cref="KeyBindingSet"/>.</summary>
public enum GameKey
{
    /// <summary>Select the next plate "up" on screen.</summary>
    SelectUp,
    /// <summary>Select the next plate "down" on screen.</summary>
    SelectDown,
    MoveLeft,
    MoveRight,
    /// <summary>Reset the lock to its initial layout (no penalty in game).</summary>
    ResetLock,
}

/// <summary>Application operating mode, chosen in the Configuration tab.</summary>
public enum OperatingMode
{
    /// <summary>Started by the start hotkey; key bindings come from settings.</summary>
    Manual,
    /// <summary>Background watcher detects the minigame, reads key hints from screen (OCR) and solves automatically.</summary>
    Auto,
}
