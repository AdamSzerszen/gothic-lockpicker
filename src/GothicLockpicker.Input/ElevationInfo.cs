using GothicLockpicker.Input.Native;

namespace GothicLockpicker.Input;

/// <summary>
/// Token elevation queries. Input injection into an elevated (admin) game from a non-elevated process is
/// silently dropped or rejected by UIPI, so the App should warn when <see cref="IsProcessElevated"/> is true
/// (or null) while <see cref="IsCurrentProcessElevated"/> is false.
/// </summary>
public static class ElevationInfo
{
    /// <summary>True when this process runs with an elevated (administrator) token.</summary>
    public static bool IsCurrentProcessElevated() =>
        QueryTokenElevation(NativeMethods.GetCurrentProcess()) ?? Environment.IsPrivilegedProcess;

    /// <summary>
    /// True/false when the elevation of process <paramref name="pid"/> could be determined; null when access was
    /// denied (from a non-elevated caller this usually means the target IS elevated) or the process does not exist.
    /// </summary>
    public static bool? IsProcessElevated(int pid)
    {
        if (pid <= 0)
            return null;
        if (pid == Environment.ProcessId)
            return IsCurrentProcessElevated();

        var process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (process == 0)
            return null;
        try
        {
            return QueryTokenElevation(process);
        }
        finally
        {
            NativeMethods.CloseHandle(process);
        }
    }

    /// <summary>
    /// True when key injection into process <paramref name="pid"/> is likely blocked by UIPI:
    /// the target is (or probably is) elevated while this process is not.
    /// </summary>
    public static bool IsInputLikelyBlocked(int pid)
    {
        if (IsCurrentProcessElevated())
            return false;
        return IsProcessElevated(pid) ?? true;
    }

    private static unsafe bool? QueryTokenElevation(nint process)
    {
        if (!NativeMethods.OpenProcessToken(process, NativeMethods.TOKEN_QUERY, out var token))
            return null;
        try
        {
            TOKEN_ELEVATION elevation;
            if (!NativeMethods.GetTokenInformation(token, NativeMethods.TokenElevation, &elevation,
                    (uint)sizeof(TOKEN_ELEVATION), out _))
            {
                return null;
            }

            return elevation.TokenIsElevated != 0;
        }
        finally
        {
            NativeMethods.CloseHandle(token);
        }
    }
}
