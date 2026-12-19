namespace GothicLockpicker.Core.Abstractions;

/// <summary>A physical keyboard key, identified by its hardware scan code (what SendInput with KEYEVENTF_SCANCODE needs).</summary>
/// <param name="DisplayName">Human-readable name, e.g. "W", "Left Arrow", "Space".</param>
/// <param name="ScanCode">Set-1 make code, e.g. 0x11 for W.</param>
/// <param name="Extended">True for E0-prefixed keys (arrows, right Ctrl, ...).</param>
public sealed record KeyBinding(string DisplayName, ushort ScanCode, bool Extended = false)
{
    public override string ToString() => DisplayName;
}

/// <summary>Physical keys for each <see cref="GameKey"/>. Mutable-friendly record for JSON settings.</summary>
public sealed record KeyBindingSet
{
    public KeyBinding SelectUp { get; init; } = new("W", 0x11);
    public KeyBinding SelectDown { get; init; } = new("S", 0x1F);
    public KeyBinding MoveLeft { get; init; } = new("A", 0x1E);
    public KeyBinding MoveRight { get; init; } = new("D", 0x20);
    public KeyBinding ResetLock { get; init; } = new("R", 0x13);

    public static KeyBindingSet Default { get; } = new();

    public KeyBinding Get(GameKey key) => key switch
    {
        GameKey.SelectUp => SelectUp,
        GameKey.SelectDown => SelectDown,
        GameKey.MoveLeft => MoveLeft,
        GameKey.MoveRight => MoveRight,
        GameKey.ResetLock => ResetLock,
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, null),
    };

    public KeyBindingSet With(GameKey key, KeyBinding binding) => key switch
    {
        GameKey.SelectUp => this with { SelectUp = binding },
        GameKey.SelectDown => this with { SelectDown = binding },
        GameKey.MoveLeft => this with { MoveLeft = binding },
        GameKey.MoveRight => this with { MoveRight = binding },
        GameKey.ResetLock => this with { ResetLock = binding },
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, null),
    };

    /// <summary>Overlay keys found on screen (OCR) on top of this set; missing ones keep the fallback.</summary>
    public KeyBindingSet MergedWith(KeyHints hints)
    {
        var result = this;
        foreach (var (key, binding) in hints.Keys)
            result = result.With(key, binding);
        return result;
    }

    /// <summary>True when one physical key is bound to two different actions (the lock cannot be operated like that).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasDuplicateKeys => new[] { SelectUp, SelectDown, MoveLeft, MoveRight, ResetLock }
        .GroupBy(b => (b.ScanCode, b.Extended)).Any(g => g.Count() > 1);
}

/// <summary>Key bindings read from the on-screen control hints of the minigame (Auto mode).</summary>
/// <param name="Keys">Only the keys that were recognised; may be partial or empty.</param>
/// <param name="Confidence">0..1.</param>
/// <param name="RawText">Raw OCR text, for logs.</param>
public sealed record KeyHints(IReadOnlyDictionary<GameKey, KeyBinding> Keys, double Confidence, string RawText)
{
    public static KeyHints Empty { get; } = new(new Dictionary<GameKey, KeyBinding>(), 0, string.Empty);
    /// <summary>One physical key was read for two different actions: at least one of them is a misreading.</summary>
    public bool HasDuplicateKeys => Keys.Values.GroupBy(b => (b.ScanCode, b.Extended)).Any(g => g.Count() > 1);

    /// <summary>All four movement keys were read, without contradictions.</summary>
    public bool IsComplete => !HasDuplicateKeys && Keys.ContainsKey(GameKey.SelectUp) && Keys.ContainsKey(GameKey.SelectDown)
                              && Keys.ContainsKey(GameKey.MoveLeft) && Keys.ContainsKey(GameKey.MoveRight);
}

/// <summary>Modifier flags matching Win32 RegisterHotKey MOD_* values.</summary>
[Flags]
public enum HotkeyModifiers : uint
{
    None = 0,
    Alt = 0x1,
    Control = 0x2,
    Shift = 0x4,
    Win = 0x8,
}

/// <summary>A global hotkey (virtual-key code + modifiers), used for Start (Manual mode) and Abort.</summary>
public sealed record HotkeyBinding(uint VirtualKey, HotkeyModifiers Modifiers, string DisplayName)
{
    public static HotkeyBinding DefaultStart { get; } = new(0x77, HotkeyModifiers.None, "F8");
    public static HotkeyBinding DefaultAbort { get; } = new(0x78, HotkeyModifiers.None, "F9");
    public override string ToString() => DisplayName;
}
