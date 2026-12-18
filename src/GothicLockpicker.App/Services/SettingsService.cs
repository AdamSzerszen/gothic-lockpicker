using System.Text.Json;
using System.Text.Json.Serialization;
using GothicLockpicker.Core.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GothicLockpicker.App.Services;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as indented JSON (enums as strings). A missing or corrupt file yields
/// defaults (a corrupt file is kept as *.corrupt and a warning is logged). The single <see cref="Settings"/> instance is
/// shared by all components (the vision pipeline reads it live), so it is mutated in place and never replaced.
/// Changes are saved debounced via <see cref="NotifyChanged"/>; <see cref="Flush"/> saves pending changes immediately.
/// </summary>
public sealed class SettingsService : IDisposable
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(500);

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ILogger _log;
    private readonly TimeSpan _debounce;
    private readonly object _sync = new();
    private readonly Timer _timer;
    private bool _pending;
    private bool _disposed;

    public SettingsService(string filePath, ILogger<SettingsService>? logger = null, TimeSpan? debounce = null)
    {
        FilePath = filePath;
        _log = (ILogger?)logger ?? NullLogger.Instance;
        _debounce = debounce ?? DefaultDebounce;
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        Settings = Load(filePath, _log);
    }

    public string FilePath { get; }

    /// <summary>The live settings instance.</summary>
    public AppSettings Settings { get; }

    /// <summary>Raised (on the caller's thread) by <see cref="NotifyChanged"/>.</summary>
    public event EventHandler? Changed;

    /// <summary>Call after modifying <see cref="Settings"/>: raises <see cref="Changed"/> and schedules a debounced save.</summary>
    public void NotifyChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
        lock (_sync)
        {
            if (_disposed) return;
            _pending = true;
            _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Saves pending changes now.</summary>
    public void Flush()
    {
        lock (_sync)
        {
            if (!_pending) return;
            _pending = false;
            SaveCore();
        }
    }

    /// <summary>Saves unconditionally.</summary>
    public void Save()
    {
        lock (_sync)
        {
            _pending = false;
            SaveCore();
        }
    }

    private void SaveCore()
    {
        try
        {
            Save(FilePath, Settings);
            _log.LogDebug("Settings saved to {Path}", FilePath);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Saving settings to {Path} failed.", FilePath);
        }
    }

    /// <summary>Reads settings from <paramref name="path"/>; defaults when missing or unreadable.</summary>
    public static AppSettings Load(string path, ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        if (!File.Exists(path))
        {
            logger.LogInformation("No settings file at {Path}; using defaults.", path);
            return new AppSettings();
        }

        try
        {
            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
                           ?? throw new JsonException("The settings file is empty.");
            return Normalize(settings);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            logger.LogWarning(e, "Settings file {Path} is corrupt or unreadable; using defaults.", path);
            TryBackupCorrupt(path, logger);
            return new AppSettings();
        }
    }

    /// <summary>Writes settings atomically (temp file + replace).</summary>
    public static void Save(string path, AppSettings settings)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Repairs null / out-of-range values that a hand-edited or old file may contain.</summary>
    public static AppSettings Normalize(AppSettings s)
    {
        var defaults = new AppSettings();
        var b = s.Bindings ?? KeyBindingSet.Default;
        var d = KeyBindingSet.Default;
        s.Bindings = b with
        {
            SelectUp = Valid(b.SelectUp) ?? d.SelectUp,
            SelectDown = Valid(b.SelectDown) ?? d.SelectDown,
            MoveLeft = Valid(b.MoveLeft) ?? d.MoveLeft,
            MoveRight = Valid(b.MoveRight) ?? d.MoveRight,
            ResetLock = Valid(b.ResetLock) ?? d.ResetLock,
        };
        s.StartHotkey = s.StartHotkey is { VirtualKey: > 0 } ? s.StartHotkey : HotkeyBinding.DefaultStart;
        s.AbortHotkey = s.AbortHotkey is { VirtualKey: > 0 } ? s.AbortHotkey : HotkeyBinding.DefaultAbort;
        if (!Enum.IsDefined(s.Mode)) s.Mode = defaults.Mode;
        s.KeyHoldMs = Clamp(s.KeyHoldMs, 1, 1000);
        s.MoveDelayMs = Clamp(s.MoveDelayMs, 0, 5000);
        s.StableReadTimeoutMs = Clamp(s.StableReadTimeoutMs, 100, 30000);
        s.StableReadIntervalMs = Clamp(s.StableReadIntervalMs, 10, 2000);
        s.AutoPollIntervalMs = Clamp(s.AutoPollIntervalMs, 30, 5000);
        s.AutoStableFrames = Clamp(s.AutoStableFrames, 1, 50);
        s.MaxReplans = Clamp(s.MaxReplans, 0, 50);
        if (string.IsNullOrWhiteSpace(s.GameProcessPattern)) s.GameProcessPattern = defaults.GameProcessPattern;
        s.Language = s.Language?.Trim().ToLowerInvariant() switch
        {
            "pl" => "pl",
            "en" => "en",
            _ => "auto",
        };
        if (string.IsNullOrWhiteSpace(s.VisionProfilePath)) s.VisionProfilePath = null;
        return s;

        static KeyBinding? Valid(KeyBinding? k) => k is { ScanCode: > 0 } && !string.IsNullOrEmpty(k.DisplayName) ? k : null;
        static int Clamp(int v, int min, int max) => Math.Clamp(v, min, max);
    }

    private static void TryBackupCorrupt(string path, ILogger logger)
    {
        try
        {
            File.Copy(path, path + ".corrupt", overwrite: true);
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Could not back up the corrupt settings file.");
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _timer.Dispose();
        Flush();
    }
}
