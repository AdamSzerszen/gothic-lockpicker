using GothicLockpicker.Core.Abstractions;

namespace GothicLockpicker.Core.Model;

/// <summary>One key press that moves the plate <paramref name="Plate"/> in <paramref name="Direction"/>.</summary>
public readonly record struct Move(int Plate, Direction Direction)
{
    /// <summary>The game key that performs this move (once the plate is selected).</summary>
    public GameKey Key => Direction == Direction.Left ? GameKey.MoveLeft : GameKey.MoveRight;

    /// <summary>E.g. "P2:L" or "P0:R".</summary>
    public override string ToString() => $"P{Plate}:{(Direction == Direction.Left ? 'L' : 'R')}";
}
