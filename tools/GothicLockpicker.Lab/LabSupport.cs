using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using GothicLockpicker.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace GothicLockpicker.Lab;

/// <summary>
/// Minimal IGameWindow: first process whose name matches a '*' wildcard pattern (alternatives separated by '|',
/// e.g. "GeForceNOW*|Gothic*") and has a main window.
/// </summary>
internal sealed partial class ProcessGameWindow(string pattern) : IGameWindow
{
    public const string DefaultPattern = "GeForceNOW*|Gothic*";

    private readonly Regex _regex = new(
        "^(" + string.Join("|", pattern.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => Regex.Escape(p.Replace(".exe", "", StringComparison.OrdinalIgnoreCase)).Replace("\\*", ".*").Replace("\\?", "."))) + ")$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string? MatchedProcess { get; private set; }

    public nint FindWindow()
    {
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (!_regex.IsMatch(p.ProcessName))
                    continue;
                var h = p.MainWindowHandle;
                if (h != 0)
                {
                    MatchedProcess = $"{p.ProcessName} ({p.Id}) \"{p.MainWindowTitle}\"";
                    return h;
                }
            }
            catch (Exception)
            {
                // Access denied etc.
            }
            finally
            {
                p.Dispose();
            }
        }

        return 0;
    }

    public bool IsForeground()
    {
        var h = FindWindow();
        return h != 0 && GetForegroundWindow() == h;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();
}

/// <summary>Minimal key-name resolver for the Lab (letters, digits, arrows, common names; US scan codes).</summary>
internal sealed class LabKeyNameResolver : IKeyNameResolver
{
    private static readonly Dictionary<string, KeyBinding> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = new("Space", 0x39),
        ["Spacja"] = new("Space", 0x39),
        ["Enter"] = new("Enter", 0x1C),
        ["Tab"] = new("Tab", 0x0F),
        ["Esc"] = new("Esc", 0x01),
        ["Escape"] = new("Esc", 0x01),
        ["Shift"] = new("Shift", 0x2A),
        ["Ctrl"] = new("Ctrl", 0x1D),
        ["Alt"] = new("Alt", 0x38),
        ["Up"] = new("Up Arrow", 0x48, true),
        ["Down"] = new("Down Arrow", 0x50, true),
        ["Left"] = new("Left Arrow", 0x4B, true),
        ["Right"] = new("Right Arrow", 0x4D, true),
        ["↑"] = new("Up Arrow", 0x48, true),
        ["↓"] = new("Down Arrow", 0x50, true),
        ["←"] = new("Left Arrow", 0x4B, true),
        ["→"] = new("Right Arrow", 0x4D, true),
    };

    private const string Qwerty = "QWERTYUIOP";
    private const string Asdf = "ASDFGHJKL";
    private const string Zxcv = "ZXCVBNM";

    public bool TryResolve(string name, out KeyBinding binding)
    {
        if (Named.TryGetValue(name.Trim(), out var named))
        {
            binding = named;
            return true;
        }
        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            int i;
            if ((i = Qwerty.IndexOf(c)) >= 0) { binding = new(c.ToString(), (ushort)(0x10 + i)); return true; }
            if ((i = Asdf.IndexOf(c)) >= 0) { binding = new(c.ToString(), (ushort)(0x1E + i)); return true; }
            if ((i = Zxcv.IndexOf(c)) >= 0) { binding = new(c.ToString(), (ushort)(0x2C + i)); return true; }
            if (c is >= '1' and <= '9') { binding = new(c.ToString(), (ushort)(0x02 + (c - '1'))); return true; }
            if (c == '0') { binding = new("0", 0x0B); return true; }
        }

        binding = null!;
        return false;
    }
}

/// <summary>Tiny console logger (Information and above) so the Lab does not need Microsoft.Extensions.Logging.Console.</summary>
internal sealed class ConsoleLog : ILoggerFactory, ILogger
{
    public static ConsoleLog Factory { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
            return;
        Console.Error.WriteLine($"[{logLevel}] {formatter(state, exception)}{(exception is null ? "" : " | " + exception.Message)}");
    }
}

internal static partial class LabNative
{
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsIconic(nint hWnd);
}
