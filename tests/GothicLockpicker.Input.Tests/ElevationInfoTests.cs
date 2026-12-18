using GothicLockpicker.Input;

namespace GothicLockpicker.Input.Tests;

public class ElevationInfoTests
{
    [Fact]
    public void Current_process_elevation_matches_runtime()
    {
        Assert.Equal(Environment.IsPrivilegedProcess, ElevationInfo.IsCurrentProcessElevated());
    }

    [Fact]
    public void Own_pid_is_known()
    {
        Assert.Equal(ElevationInfo.IsCurrentProcessElevated(), ElevationInfo.IsProcessElevated(Environment.ProcessId));
    }

    [Fact]
    public void Same_level_child_process_is_queryable()
    {
        // A child we start runs at our integrity level, so its token must be readable (OpenProcess path).
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c ping -n 5 127.0.0.1 >nul")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        try
        {
            Assert.Equal(ElevationInfo.IsCurrentProcessElevated(), ElevationInfo.IsProcessElevated(child.Id));
        }
        finally
        {
            child.Kill(entireProcessTree: true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue - 3)]
    public void Invalid_pid_returns_null(int pid) => Assert.Null(ElevationInfo.IsProcessElevated(pid));
}
