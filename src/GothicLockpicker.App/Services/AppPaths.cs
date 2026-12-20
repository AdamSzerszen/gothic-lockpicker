using System.Reflection;

namespace GothicLockpicker.App.Services;

/// <summary>Well-known file locations of the application.</summary>
public static class AppPaths
{
    public const string AppFolderName = "GothicLockpicker";

    /// <summary>%APPDATA%\GothicLockpicker\settings.json</summary>
    public static string SettingsFile { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolderName, "settings.json");

    /// <summary>%LOCALAPPDATA%\GothicLockpicker</summary>
    public static string LocalDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName);

    /// <summary>%LOCALAPPDATA%\GothicLockpicker\locks.json (remembered locks)</summary>
    public static string LockMemoryFile { get; } = Path.Combine(LocalDataDirectory, "locks.json");

    /// <summary>%LOCALAPPDATA%\GothicLockpicker\logs</summary>
    public static string LogsDirectory { get; } = Path.Combine(LocalDataDirectory, "logs");

    /// <summary>%LOCALAPPDATA%\GothicLockpicker\snapshots</summary>
    public static string SnapshotsDirectory { get; } = Path.Combine(LocalDataDirectory, "snapshots");
}

/// <summary>Version information shown in the UI and written to snapshots.</summary>
public static class AppInfo
{
    public static string Version { get; } = GetVersion();

    private static string GetVersion()
    {
        var asm = typeof(AppInfo).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(info)) return asm.GetName().Version?.ToString() ?? "0.0.0";
        // Strip the source revision hash ("0.1.0+abcdef").
        var plus = info.IndexOf('+');
        return plus > 0 ? info[..plus] : info;
    }
}
