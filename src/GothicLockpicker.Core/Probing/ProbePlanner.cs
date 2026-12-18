using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;

namespace GothicLockpicker.Core.Probing;

/// <summary>How an observed key press relates to the state before it.</summary>
public enum ObservationKind
{
    /// <summary>The moved plate moved by exactly one hole in the pressed direction and all other plates by at most one.</summary>
    Moved,
    /// <summary>Nothing moved (move blocked / pick strained).</summary>
    Blocked,
    /// <summary>The lock is back in its initial layout although that was not a plausible single-move outcome (pick broke).</summary>
    Reset,
    /// <summary>Anything else (misread, animation not finished, unknown game behaviour).</summary>
    Inconsistent,
    /// <summary>
    /// The result is the initial layout AND it is also a plausible single-move outcome: either a real move or a blocked move
    /// whose strain broke the pick (lock reset). Must not be learned from blindly.
    /// </summary>
    ResetOrMoved,
}

/// <summary>What the game does when a move would push a linked plate past an edge, as far as observed.</summary>
public enum EdgeBehavior
{
    /// <summary>Not observed yet.</summary>
    Unknown,
    /// <summary>The whole move is blocked (possibly straining the pick).</summary>
    Blocks,
    /// <summary>The move happens and the linked plate stays at the edge.</summary>
    Clamps,
}

/// <summary>Result of <see cref="ProbePlanner.Learn"/>.</summary>
/// <param name="Narrowed">Entries whose set of possible values became smaller.</param>
/// <param name="Contradictions">Entries whose previous knowledge contradicted the observation (overwritten).</param>
public readonly record struct LearnResult(int Narrowed, int Contradictions);

/// <summary>
/// Pure logic of link discovery: which direction to probe, how to classify an observation
/// and how to update the <see cref="LinkModel"/> from it. The I/O loop lives in the session.
/// </summary>
public static class ProbePlanner
{
    private const int MaxPos = LockConstants.HoleCount - 1;

    /// <summary>Push direction toward the center: pos &lt; 3 =&gt; Right, pos &gt; 3 =&gt; Left, 3 =&gt; Right.</summary>
    public static Direction TowardCenter(int position) => position > LockConstants.Center ? Direction.Left : Direction.Right;

    public static Direction Opposite(Direction d) => d == Direction.Left ? Direction.Right : Direction.Left;

    /// <summary>Plates that still have an unknown Left or Right column.</summary>
    public static IReadOnlyList<int> PlatesNeedingProbe(LinkModel links)
    {
        ArgumentNullException.ThrowIfNull(links);
        return Enumerable.Range(0, links.PlateCount).Where(p => !links.IsPlateKnown(p)).ToArray();
    }

    /// <summary>
    /// Visiting order with few selection presses: sweep from the selected plate toward the nearer end first, then the other side.
    /// </summary>
    public static IReadOnlyList<int> ProbeOrder(IEnumerable<int> plates, int selectedPlate)
    {
        ArgumentNullException.ThrowIfNull(plates);
        var set = plates.Distinct().OrderBy(p => p).ToList();
        if (set.Count == 0) return set;
        if (selectedPlate < 0) return set;
        var below = set.Where(p => p <= selectedPlate).OrderByDescending(p => p).ToList();
        var above = set.Where(p => p > selectedPlate).OrderBy(p => p).ToList();
        if (below.Count == 0) return above;
        if (above.Count == 0) return below;
        // Cost of going down first then up vs. up first then down.
        var downFirst = (selectedPlate - below[^1]) + (above[^1] - below[^1]);
        var upFirst = (above[^1] - selectedPlate) + (above[^1] - below[^1]);
        return downFirst <= upFirst ? below.Concat(above).ToList() : above.Concat(below).ToList();
    }

    /// <summary>
    /// Chooses the next probe push for <paramref name="plate"/>: toward the center first, then the opposite way.
    /// A direction qualifies when the moved plate stays in range, it is not known to be blocked here, and observing it
    /// would teach something (<see cref="IsInformative"/>). Null when no push is useful from this state.
    /// </summary>
    public static Direction? ChooseProbeDirection(LockState state, int plate, LinkModel links,
        EdgeBehavior edges = EdgeBehavior.Unknown, Func<Direction, bool>? isBlockedHere = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(links);
        var first = TowardCenter(state[plate]);
        foreach (var d in new[] { first, Opposite(first) })
        {
            var target = state[plate] + (int)d;
            if (target < 0 || target > MaxPos) continue; // would strain the pick
            if (isBlockedHere?.Invoke(d) == true) continue;
            var move = new Move(plate, d);
            if (links.IsCertainlyBlocked(state, move)) continue;
            if (IsInformative(links, state, move, edges)) return d;
        }
        return null;
    }

    /// <summary>
    /// True when observing <paramref name="move"/> from <paramref name="state"/> (assuming it is not blocked) narrows at least
    /// one uncertain entry of its column. A target in 1..5 is always resolved; a target at an edge that does not move is
    /// ambiguous (0 or clamped outward) unless edges are known to block.
    /// </summary>
    public static bool IsInformative(LinkModel links, LockState state, Move move, EdgeBehavior edges = EdgeBehavior.Unknown)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(state);
        for (var t = 0; t < links.PlateCount; t++)
        {
            if (t == move.Plate) continue;
            var possible = links.GetPossible(move.Direction, move.Plate, t);
            if (LinkModel.FromFlag(possible) is not null) continue;
            var p = state[t];
            if (p > 0 && p < MaxPos) return true;
            if (edges == EdgeBehavior.Blocks) return true;
            // At an edge: "stays" covers {0, outward}; informative only if an inward value is possible too.
            var inward = p == 0 ? LinkValues.Plus : LinkValues.Minus;
            if ((possible & inward) != 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Classifies a move press using the lockpick counter as extra evidence: <paramref name="pickBroke"/> true = the counter
    /// dropped during the press (the move strained the pick, so nothing moved unless the lock was reset); false = the counter
    /// is read and did not drop (so the result cannot be a pick-break reset); null = counter not available.
    /// </summary>
    public static ObservationKind Classify(LockState before, LockState after, Move move, LockState? initial, bool? pickBroke)
    {
        var kind = Classify(before, after, move, initial);
        return pickBroke switch
        {
            true when before == after => ObservationKind.Blocked,
            true when initial is not null && after == initial => ObservationKind.Reset,
            true => ObservationKind.Inconsistent,
            false when kind == ObservationKind.ResetOrMoved => ObservationKind.Moved,
            _ => kind,
        };
    }

    /// <summary>Classifies the observation of one move press.</summary>
    public static ObservationKind Classify(LockState before, LockState after, Move move, LockState? initial)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (before.PlateCount != after.PlateCount) return ObservationKind.Inconsistent;
        if (before == after) return ObservationKind.Blocked;
        var plausible = after[move.Plate] - before[move.Plate] == (int)move.Direction;
        for (var t = 0; plausible && t < before.PlateCount; t++)
            if (Math.Abs(after[t] - before[t]) > 1) plausible = false;
        var isInitial = initial is not null && after == initial;
        if (plausible) return isInitial ? ObservationKind.ResetOrMoved : ObservationKind.Moved;
        if (isInitial) return ObservationKind.Reset;
        return ObservationKind.Inconsistent;
    }

    /// <summary>
    /// True when a <see cref="ObservationKind.Moved"/> observation proves that the game clamps linked plates at the edges:
    /// a target with a known outward link sat at the edge and stayed there while the move happened. Call before <see cref="Learn"/>.
    /// </summary>
    public static bool ShowsClamping(LinkModel links, LockState before, LockState after, Move move)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        for (var t = 0; t < links.PlateCount; t++)
        {
            if (t == move.Plate || links.GetEffect(move.Direction, move.Plate, t) is not { } v || v == 0) continue;
            var target = before[t] + v;
            if ((target < 0 || target > MaxPos) && after[t] == before[t]) return true;
        }
        return false;
    }

    /// <summary>
    /// Possible outcome check: could <paramref name="move"/> from <paramref name="before"/> have solved the lock under some
    /// still-possible values of its links (used when the minigame vanished right after a move)?
    /// </summary>
    public static bool CouldSolve(LinkModel links, LockState before, Move move)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(before);
        for (var t = 0; t < links.PlateCount; t++)
        {
            var need = LockConstants.Center - before[t];
            if (t == move.Plate)
            {
                if (need != (int)move.Direction) return false;
                continue;
            }
            if (need is < -1 or > 1) return false;
            var possible = links.GetPossible(move.Direction, move.Plate, t);
            if ((possible & LinkModel.ToFlag(need)) != 0) continue;
            // A clamped outward push also leaves an edge plate in place - irrelevant here because the center is not an edge.
            return false;
        }
        return true;
    }

    /// <summary>
    /// Updates the column (move.Plate, move.Direction) from a <see cref="ObservationKind.Moved"/> observation.
    /// A target that moved gives an exact value; a target that did not move gives 0, unless it sat at an edge and edges
    /// may clamp (then {0, outward} stays possible). With <see cref="EdgeBehavior.Blocks"/> an outward link would have blocked
    /// the whole move, so a non-moving edge target is exactly 0.
    /// </summary>
    public static LearnResult Learn(LinkModel links, LockState before, LockState after, Move move, EdgeBehavior edges = EdgeBehavior.Unknown)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        int narrowed = 0, contradictions = 0;
        for (var t = 0; t < links.PlateCount; t++)
        {
            if (t == move.Plate) continue;
            var delta = after[t] - before[t];
            LinkValues allowed;
            if (delta != 0) allowed = LinkModel.ToFlag(Math.Clamp(delta, -1, 1));
            else if (edges == EdgeBehavior.Blocks) allowed = LinkValues.Zero;
            else if (before[t] == 0) allowed = LinkValues.Zero | LinkValues.Minus;
            else if (before[t] == MaxPos) allowed = LinkValues.Zero | LinkValues.Plus;
            else allowed = LinkValues.Zero;

            var old = links.GetPossible(move.Direction, move.Plate, t);
            var updated = old & allowed;
            if (updated == LinkValues.None)
            {
                contradictions++;
                updated = allowed;
            }
            if (updated != old)
            {
                if ((updated & ~old) == 0) narrowed++;
                links.SetPossible(move.Direction, move.Plate, t, updated);
            }
        }
        return new LearnResult(narrowed, contradictions);
    }

    /// <summary>
    /// Edge plates that may have caused a block of <paramref name="move"/> at <paramref name="before"/>: plates at an edge whose
    /// link may push them outward. If none qualifies (earlier knowledge contradicts the block), all edge plates are returned.
    /// </summary>
    public static IReadOnlyList<int> BlockCandidates(LinkModel links, LockState before, Move move)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(before);
        var edge = new List<int>();
        var possible = new List<int>();
        for (var t = 0; t < links.PlateCount; t++)
        {
            if (t == move.Plate) continue;
            LinkValues outward;
            if (before[t] == 0) outward = LinkValues.Minus;
            else if (before[t] == MaxPos) outward = LinkValues.Plus;
            else continue;
            edge.Add(t);
            if ((links.GetPossible(move.Direction, move.Plate, t) & outward) != 0) possible.Add(t);
        }
        return possible.Count > 0 ? possible : edge;
    }

    /// <summary>
    /// Handles a move that was expected to be possible but nothing moved: some link must push a plate that sits at an edge
    /// outward. When only one edge plate can explain the block, its entry becomes exactly the outward value; when the model
    /// contradicts the block, the edge entries are widened so the outward value becomes possible again.
    /// Returns the number of entries changed (0 = nothing learned).
    /// </summary>
    public static int MarkBlocked(LinkModel links, LockState before, Move move)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(before);
        if (links.IsCertainlyBlocked(before, move)) return 0; // already explained by the model
        var candidates = BlockCandidates(links, before, move);
        var changed = 0;
        foreach (var t in candidates)
        {
            var outward = before[t] == 0 ? LinkValues.Minus : LinkValues.Plus;
            var old = links.GetPossible(move.Direction, move.Plate, t);
            var updated = candidates.Count == 1 ? outward : old | outward;
            if (updated == old) continue;
            links.SetPossible(move.Direction, move.Plate, t, updated);
            changed++;
        }
        return changed;
    }
}
