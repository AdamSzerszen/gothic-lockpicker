using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;

namespace GothicLockpicker.Core.Solving;

/// <summary>One concrete key press of an <see cref="ActionPlan"/>.</summary>
/// <param name="Key">Logical key to press.</param>
/// <param name="Move">The move performed by this press, or null for a plate-selection press.</param>
/// <param name="SelectedAfter">Selected plate index after the press.</param>
public sealed record PlannedAction(GameKey Key, Move? Move, int SelectedAfter)
{
    public override string ToString() => Move is { } m ? $"{Key}({m})" : $"{Key}->P{SelectedAfter}";
}

/// <summary>A move list translated into the exact key sequence.</summary>
public sealed record ActionPlan(IReadOnlyList<Move> Moves, IReadOnlyList<PlannedAction> Actions)
{
    public static ActionPlan Empty { get; } = new(Array.Empty<Move>(), Array.Empty<PlannedAction>());

    public int KeyPresses => Actions.Count;

    public IEnumerable<GameKey> Keys => Actions.Select(a => a.Key);

    public override string ToString() => string.Join(' ', Actions);
}

/// <summary>Turns solver moves into concrete <see cref="GameKey"/> presses using the learned selection behaviour.</summary>
public static class MovePlanner
{
    public static ActionPlan Build(IReadOnlyList<Move> moves, int selectedPlate, int plateCount, NavigationModel navigation)
    {
        ArgumentNullException.ThrowIfNull(moves);
        ArgumentNullException.ThrowIfNull(navigation);
        var actions = new List<PlannedAction>();
        var sel = selectedPlate;
        foreach (var move in moves)
        {
            if (move.Plate < 0 || move.Plate >= plateCount) throw new ArgumentOutOfRangeException(nameof(moves));
            if (sel >= 0 && sel != move.Plate)
            {
                foreach (var key in navigation.KeysToSelect(sel, move.Plate, plateCount))
                {
                    sel = ((sel + navigation.StepOf(key)) % plateCount + plateCount) % plateCount;
                    actions.Add(new PlannedAction(key, null, sel));
                }
            }
            sel = move.Plate;
            actions.Add(new PlannedAction(move.Key, move, sel));
        }
        return new ActionPlan(moves.ToArray(), actions);
    }
}
