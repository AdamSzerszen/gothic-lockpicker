using GothicLockpicker.Input;

namespace GothicLockpicker.Input.Tests;

public class GameWindowTests
{
    [Theory]
    [InlineData("Gothic", "Gothic*", true)]
    [InlineData("GothicRemake-Win64-Shipping", "Gothic*", true)]
    [InlineData("gothicremake", "GOTHIC*", true)]
    [InlineData("Gothic1Remake", "*Remake", true)]
    [InlineData("G1R-Win64-Shipping", "G1R*Shipping", true)]
    [InlineData("Gothic", "Gothic.exe", true)]
    [InlineData("Gothic.exe", "Gothic", true)]
    [InlineData("Gothic", "Goth?c", true)]
    [InlineData("notepad", "Gothic*", false)]
    [InlineData("MyGothic", "Gothic*", false)]
    [InlineData("Gothic", "", false)]
    [InlineData("Gothic", "*", true)]
    public void Pattern_matching(string process, string pattern, bool expected) =>
        Assert.Equal(expected, GameWindow.MatchesPattern(process, pattern));

    [Theory]
    [InlineData("GothicLockpicker", true)]
    [InlineData("GothicLockpicker.Lab", true)]
    [InlineData("GothicRemake", false)]
    public void Own_application_is_excluded(string process, bool expected) =>
        Assert.Equal(expected, GameWindow.IsOwnApplication(process));

    [Fact]
    public void No_matching_process_returns_zero()
    {
        var w = new GameWindow(() => "NoSuchProcess_" + Guid.NewGuid().ToString("N"));
        Assert.Equal(0, w.FindWindow());
        Assert.False(w.IsForeground());
        Assert.Null(w.ProcessId);
    }

    [Fact]
    public void Enumerates_top_level_windows()
    {
        // Any interactive desktop has at least one top-level window.
        Assert.NotEmpty(GameWindow.EnumerateTopLevelWindows());
    }

    [Fact]
    public void Client_rect_of_invalid_window_fails()
    {
        Assert.False(GameWindow.TryGetClientRectOnScreen(0, out _));
    }
}
