namespace GothicLockpicker.Core.Abstractions;

/// <summary>User settings, persisted as JSON in %APPDATA%\GothicLockpicker\settings.json by the App.</summary>
public sealed class AppSettings
{
    public OperatingMode Mode { get; set; } = OperatingMode.Manual;

    /// <summary>Minigame keys used in Manual mode, and as fallback in Auto mode when OCR fails.</summary>
    public KeyBindingSet Bindings { get; set; } = KeyBindingSet.Default;

    public HotkeyBinding StartHotkey { get; set; } = HotkeyBinding.DefaultStart;
    public HotkeyBinding AbortHotkey { get; set; } = HotkeyBinding.DefaultAbort;

    /// <summary>How long a key is held down.</summary>
    public int KeyHoldMs { get; set; } = 40;
    /// <summary>Pause after each key press before reading the screen.</summary>
    public int MoveDelayMs { get; set; } = 120;
    /// <summary>Timeout for a stable reading (waiting for animations).</summary>
    public int StableReadTimeoutMs { get; set; } = 2000;
    /// <summary>Interval between frames in stable reading.</summary>
    public int StableReadIntervalMs { get; set; } = 60;

    /// <summary>
    /// Process name pattern(s) of the window showing the game, '*' wildcard allowed, without ".exe";
    /// alternatives separated by ';'. Default covers GeForce NOW (cloud streaming client) and a local install.
    /// </summary>
    public string GameProcessPattern { get; set; } = "GeForceNOW;Gothic*";

    /// <summary>
    /// True when the game is streamed (GeForce NOW etc.): higher latency and compression artefacts,
    /// so the app uses longer waits and more tolerant stability checks.
    /// </summary>
    public bool CloudStreaming { get; set; } = true;

    /// <summary>"auto" (system language), "pl" or "en".</summary>
    public string Language { get; set; } = "auto";

    public bool ShowDebugOverlay { get; set; }

    /// <summary>Auto mode: watcher polling interval.</summary>
    public int AutoPollIntervalMs { get; set; } = 250;
    /// <summary>Auto mode: consecutive visible frames required before solving starts.</summary>
    public int AutoStableFrames { get; set; } = 3;

    /// <summary>Max re-plan attempts after a mismatch between predicted and observed state.</summary>
    public int MaxReplans { get; set; } = 3;

    /// <summary>Optional path to a custom vision-profile.json; null = built-in default next to the exe.</summary>
    public string? VisionProfilePath { get; set; }

    public bool FirstRunWarningAccepted { get; set; }

    /// <summary>Save a debug screenshot + state dump when a session fails.</summary>
    public bool SaveFailureSnapshots { get; set; } = true;
}
