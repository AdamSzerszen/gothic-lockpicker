using System.Diagnostics;
using System.Runtime.InteropServices;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input.Native;
using Microsoft.Extensions.Logging;

namespace GothicLockpicker.Input;

/// <summary>Rectangle in virtual-screen pixel coordinates (physical pixels; the process should be per-monitor DPI aware).</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>
/// Locates the game's main window: the largest visible top-level window owned by a process whose name matches
/// <see cref="AppSettings.GameProcessPattern"/> ('*' wildcard, case-insensitive, without ".exe").
/// Processes of this application itself ("GothicLockpicker*") are always excluded, because the default
/// pattern "Gothic*" would otherwise match them.
/// </summary>
public sealed class GameWindow : IGameWindow
{
    private static readonly TimeSpan NegativeCacheTime = TimeSpan.FromMilliseconds(500);

    private readonly Func<string> _patternProvider;
    private readonly ILogger? _logger;
    private readonly Lock _gate = new();
    private readonly int _ownPid = Environment.ProcessId;

    private nint _hwnd;
    private int _pid;
    private string? _cachedPattern;
    private long _lastFailedSearch = long.MinValue;

    /// <param name="processPatternProvider">Returns the current pattern, e.g. <c>() =&gt; settings.GameProcessPattern</c>.</param>
    public GameWindow(Func<string> processPatternProvider, ILogger? logger = null)
    {
        _patternProvider = processPatternProvider ?? throw new ArgumentNullException(nameof(processPatternProvider));
        _logger = logger;
    }

    /// <summary>Process id of the last found game window, or null.</summary>
    public int? ProcessId
    {
        get
        {
            lock (_gate)
                return _hwnd != 0 ? _pid : null;
        }
    }

    /// <inheritdoc />
    public nint FindWindow()
    {
        var pattern = (_patternProvider() ?? string.Empty).Trim();
        lock (_gate)
        {
            if (!string.Equals(pattern, _cachedPattern, StringComparison.Ordinal))
            {
                _cachedPattern = pattern;
                _hwnd = 0;
                _pid = 0;
                _lastFailedSearch = long.MinValue;
            }

            if (_hwnd != 0 && NativeMethods.IsWindow(_hwnd) && NativeMethods.IsWindowVisible(_hwnd)
                && GetWindowPid(_hwnd) == _pid)
            {
                return _hwnd;
            }

            if (_hwnd != 0)
            {
                _logger?.LogInformation("Game window 0x{Hwnd:X} is gone, searching again", _hwnd);
                _hwnd = 0;
                _pid = 0;
            }

            // Avoid enumerating all processes on every call while the game is not running.
            if (_lastFailedSearch != long.MinValue && Stopwatch.GetElapsedTime(_lastFailedSearch) < NegativeCacheTime)
                return 0;

            var (hwnd, pid) = Search(pattern);
            if (hwnd == 0)
            {
                _lastFailedSearch = Stopwatch.GetTimestamp();
                return 0;
            }

            _hwnd = hwnd;
            _pid = pid;
            _lastFailedSearch = long.MinValue;
            _logger?.LogInformation("Found game window 0x{Hwnd:X} \"{Title}\" (pid {Pid})", hwnd, GetWindowTitle(hwnd), pid);
            return hwnd;
        }
    }

    /// <inheritdoc />
    public bool IsForeground()
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == 0)
            return false;
        var game = FindWindow();
        if (game == 0)
            return false;
        if (fg == game)
            return true;
        // Any window of the game process counts (UE may use helper/child top-level windows).
        var fgPid = GetWindowPid(fg);
        return fgPid != 0 && fgPid == ProcessId;
    }

    /// <summary>Forget the cached window and search again on the next call.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _hwnd = 0;
            _pid = 0;
            _lastFailedSearch = long.MinValue;
        }
    }

    /// <summary>Client area of <paramref name="hwnd"/> in screen coordinates (for the debug overlay).</summary>
    public static bool TryGetClientRectOnScreen(nint hwnd, out ScreenRect rect)
    {
        rect = default;
        if (hwnd == 0 || !NativeMethods.GetClientRect(hwnd, out var rc))
            return false;
        var origin = new POINT { x = 0, y = 0 };
        if (!NativeMethods.ClientToScreen(hwnd, ref origin))
            return false;
        rect = new ScreenRect(origin.x, origin.y, rc.right - rc.left, rc.bottom - rc.top);
        return true;
    }

    /// <summary>Title of a window ("" if none).</summary>
    public static unsafe string GetWindowTitle(nint hwnd)
    {
        var len = NativeMethods.GetWindowTextLength(hwnd);
        if (len <= 0)
            return string.Empty;
        var buffer = new char[len + 1];
        fixed (char* p = buffer)
        {
            var n = NativeMethods.GetWindowText(hwnd, p, buffer.Length);
            return n > 0 ? new string(p, 0, n) : string.Empty;
        }
    }

    /// <summary>
    /// Case-insensitive wildcard match ('*' = any sequence, '?' = one char). A trailing ".exe" in the pattern is ignored.
    /// Several alternative patterns may be given separated by ';' or ',' (e.g. "GeForceNOW;Gothic*").
    /// </summary>
    public static bool MatchesPattern(string processName, string pattern)
    {
        ArgumentNullException.ThrowIfNull(processName);
        pattern ??= string.Empty;
        if (pattern.IndexOfAny([';', ',']) >= 0)
        {
            foreach (var part in pattern.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (MatchesSinglePattern(processName, part))
                    return true;
            return false;
        }
        return MatchesSinglePattern(processName, pattern);
    }

    private static bool MatchesSinglePattern(string processName, string pattern)
    {
        pattern = pattern.Trim();
        if (pattern.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            pattern = pattern[..^4];
        if (processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            processName = processName[..^4];
        if (pattern.Length == 0)
            return false;
        return WildcardMatch(processName.AsSpan(), pattern.AsSpan());
    }

    private static bool WildcardMatch(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern)
    {
        // Iterative glob matching with single backtrack point (linear for typical patterns).
        int t = 0, p = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            {
                t++;
                p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }

    internal static bool IsOwnApplication(string processName) =>
        processName.StartsWith("GothicLockpicker", StringComparison.OrdinalIgnoreCase);

    private (nint Hwnd, int Pid) Search(string pattern)
    {
        if (pattern.Length == 0)
            return (0, 0);

        var pids = new HashSet<int>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.Id != _ownPid && !IsOwnApplication(p.ProcessName) && MatchesPattern(p.ProcessName, pattern))
                        pids.Add(p.Id);
                }
                catch (InvalidOperationException)
                {
                    // Process exited while enumerating.
                }
            }
        }

        if (pids.Count == 0)
            return (0, 0);

        nint best = 0;
        var bestPid = 0;
        long bestArea = -1;
        foreach (var hwnd in EnumerateTopLevelWindows())
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
                continue;
            var pid = GetWindowPid(hwnd);
            if (!pids.Contains(pid))
                continue;
            // Minimized windows report a tiny client rect; still accept them as a last resort.
            long area = NativeMethods.GetClientRect(hwnd, out var rc)
                ? (long)Math.Max(0, rc.right - rc.left) * Math.Max(0, rc.bottom - rc.top)
                : 0;
            if (area > bestArea)
            {
                best = hwnd;
                bestPid = pid;
                bestArea = area;
            }
        }

        return (best, bestPid);
    }

    private static int GetWindowPid(nint hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return (int)pid;
    }

    internal static unsafe List<nint> EnumerateTopLevelWindows()
    {
        var list = new List<nint>(256);
        var handle = GCHandle.Alloc(list);
        try
        {
            NativeMethods.EnumWindows(&EnumWindowsCallback, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        return list;
    }

    [UnmanagedCallersOnly]
    private static int EnumWindowsCallback(nint hwnd, nint lParam)
    {
        try
        {
            var list = (List<nint>)GCHandle.FromIntPtr(lParam).Target!;
            list.Add(hwnd);
            return 1;
        }
        catch
        {
            // Exceptions must not cross the native boundary.
            return 0;
        }
    }
}
