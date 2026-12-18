using GothicLockpicker.Input;

namespace GothicLockpicker.App.Orchestration;

/// <summary><see cref="IGameEnvironment"/> over the real <see cref="GameWindow"/>.</summary>
public sealed class GameEnvironment(GameWindow window) : IGameEnvironment
{
    public GameWindow Window { get; } = window;

    public bool IsGameWindowFound() => Window.FindWindow() != 0;

    public bool IsGameForeground() => Window.IsForeground();

    public bool IsInputLikelyBlocked()
    {
        if (Window.FindWindow() == 0 || Window.ProcessId is not { } pid) return false;
        return ElevationInfo.IsInputLikelyBlocked(pid);
    }
}
