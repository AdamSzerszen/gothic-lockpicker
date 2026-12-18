using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;

namespace GothicLockpicker.Core.Solving;

/// <summary>Options of <see cref="LockSolver"/>.</summary>
public sealed record SolverOptions
{
    public static SolverOptions Default { get; } = new();

    /// <summary>Plate selection wraps around top/bottom (switch cost = circular distance instead of |i-j|).</summary>
    public bool SelectionWraps { get; init; }

    /// <summary>
    /// Extra cost added to a move whose link column is not fully known. Makes the solver prefer certain moves;
    /// 0 = pure key-press minimisation (unknown entries are predicted as 0 either way).
    /// </summary>
    public int UncertainMovePenalty { get; init; } = 3;

    /// <summary>
    /// True: a move is allowed only if NO possible value of its uncertain link entries can push a plate outside 0..6.
    /// False: uncertain entries are assumed to be their nominal value (0 when possible) - "aggressive" fallback.
    /// </summary>
    public bool Conservative { get; init; } = true;

    /// <summary>Moves known to be blocked in specific states (state code, plate, direction); never generated there.</summary>
    public IReadOnlySet<(int Code, int Plate, Direction Direction)>? ForbiddenMoves { get; init; }

    /// <summary>
    /// Learned block rules: the move is never generated in a state where every condition (target plate at position) holds,
    /// because one of those edge plates is pushed outward by the move (observed as a blocked move).
    /// </summary>
    public IReadOnlyList<BlockedPattern>? BlockedPatterns { get; init; }

    /// <summary>
    /// The game is known to block a move that would push a linked plate past an edge (instead of clamping). Only affects
    /// what <see cref="LockSolver.Explore"/> considers informative: then an edge target that stays put proves the link is 0.
    /// </summary>
    public bool EdgesBlock { get; init; }
}

/// <summary>
/// A move observed as blocked: it stays blocked whenever all listed plates sit at the same edge positions again
/// (links do not depend on the state, and one of them pushes its plate past the edge).
/// </summary>
public sealed record BlockedPattern(int Plate, Direction Direction, IReadOnlyList<(int Target, int Position)> Conditions)
{
    public bool Matches(LockState state) => Conditions.All(c => state[c.Target] == c.Position);

    public override string ToString() => $"{new Move(Plate, Direction)} blocked when " + string.Join(", ", Conditions.Select(c => $"P{c.Target}={c.Position}"));
}

/// <summary>Result of a successful search.</summary>
/// <param name="Moves">Moves in execution order (empty if the start is already solved).</param>
/// <param name="KeyPresses">Total key presses: moves + plate switches from the start selection.</param>
/// <param name="UncertainMoves">Number of moves whose link column was not fully known.</param>
/// <param name="NodesExpanded">Search statistics.</param>
public sealed record SolverResult(IReadOnlyList<Move> Moves, int KeyPresses, int UncertainMoves, long NodesExpanded);

/// <summary>
/// Optimal solver: Dijkstra (Dial's bucket queue, small integer costs) over (lock state, selected plate).
/// Edges: select next/previous plate (cost 1), move selected plate left/right (cost 1 + optional penalty).
/// Moves that would push any plate outside 0..6 are never generated, so planned paths are always in range.
/// Uses flat arrays of 3 bytes per node; 7 plates = 5.8M nodes. Not thread-safe per instance (buffers are reused);
/// use <see cref="Shared"/> for a per-thread instance.
/// </summary>
public sealed class LockSolver
{
    private const byte ActNone = 0, ActIndexUp = 1, ActIndexDown = 2, ActLeft = 3, ActRight = 4;
    private const int CacheLimitNodes = 8_000_000; // do not keep buffers bigger than this alive between calls

    [ThreadStatic] private static LockSolver? _shared;

    private ushort[]? _dist;
    private byte[]? _act;

    /// <summary>Per-thread reusable instance.</summary>
    public static LockSolver Shared => _shared ??= new LockSolver();

    /// <summary>Convenience: optimal move list or null if no solution exists under the model.</summary>
    public IReadOnlyList<Move>? Solve(LockState start, int selectedPlate, LinkModel links, SolverOptions? options = null, CancellationToken ct = default) =>
        SolveDetailed(start, selectedPlate, links, options, ct)?.Moves;

    /// <param name="start">Current state.</param>
    /// <param name="selectedPlate">Currently selected plate, or -1 if unknown (then any start selection is free).</param>
    /// <param name="links">Link model; uncertain entries are handled according to <paramref name="options"/>.</param>
    /// <param name="options">Solver options.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The cheapest plan, or null when the solved state is unreachable.</returns>
    public SolverResult? SolveDetailed(LockState start, int selectedPlate, LinkModel links, SolverOptions? options = null, CancellationToken ct = default) =>
        Run(start, selectedPlate, links, options, explore: false, ct);

    /// <summary>
    /// Exploration search for when no solution exists under the current (partially unknown) model: cheapest path
    /// (moves valid under <see cref="SolverOptions.Conservative"/> semantics) to a state where a move with uncertain links is
    /// valid and informative, i.e. observing it narrows at least one uncertain entry. The last move of the result is that
    /// informative move. Returns a solution instead if the solved state is reached first; null if neither is reachable.
    /// With conservative semantics every move of the path is certainly safe.
    /// </summary>
    public SolverResult? Explore(LockState start, int selectedPlate, LinkModel links, SolverOptions? options = null, CancellationToken ct = default) =>
        Run(start, selectedPlate, links, (options ?? SolverOptions.Default) with { UncertainMovePenalty = 0 }, explore: true, ct);

    private SolverResult? Run(LockState start, int selectedPlate, LinkModel links, SolverOptions? options, bool explore, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(links);
        options ??= SolverOptions.Default;
        var n = start.PlateCount;
        if (links.PlateCount != n) throw new ArgumentException("Plate count of state and link model differ.");
        if (selectedPlate < -1 || selectedPlate >= n) throw new ArgumentOutOfRangeException(nameof(selectedPlate));
        if (options.UncertainMovePenalty < 0) throw new ArgumentOutOfRangeException(nameof(options));

        if (start.IsSolved) return new SolverResult(Array.Empty<Move>(), 0, 0, 0);

        var stateCount = LockState.StateCount(n);
        var nodeCount = stateCount * n;
        var (dist, act) = RentBuffers(nodeCount);
        try
        {
            return Search(start, selectedPlate, links, options, explore, n, nodeCount, dist, act, ct);
        }
        finally
        {
            ReturnBuffers(dist, act);
        }
    }

    private static SolverResult? Search(LockState start, int selectedPlate, LinkModel links, SolverOptions options, bool explore,
        int n, int nodeCount, ushort[] dist, byte[] act, CancellationToken ct)
    {
        const int maxPos = LockConstants.HoleCount - 1;
        dist.AsSpan(0, nodeCount).Fill(ushort.MaxValue);

        // Move tables, index = dirIndex * n + mover (dirIndex 0 = Left, 1 = Right).
        var codeDelta = new int[2 * n];
        var lo = new int[2 * n * n];
        var hi = new int[2 * n * n];
        var moveCost = new int[2 * n];
        var uncertain = new bool[2 * n];
        var informative = new byte[2 * n * n]; // bit p set: an uncertain entry is narrowed when its target sits at position p
        for (var di = 0; di < 2; di++)
        {
            var dir = di == 0 ? Direction.Left : Direction.Right;
            for (var m = 0; m < n; m++)
            {
                var idx = di * n + m;
                for (var t = 0; t < n; t++)
                {
                    var nom = links.NominalEffect(dir, m, t);
                    var mn = options.Conservative ? links.MinEffect(dir, m, t) : nom;
                    var mx = options.Conservative ? links.MaxEffect(dir, m, t) : nom;
                    if (!links.IsKnown(dir, m, t))
                    {
                        uncertain[idx] = true;
                        var possible = links.GetPossible(dir, m, t);
                        var bits = 0b0111110; // positions 1..5 always resolve
                        if (options.EdgesBlock || (possible & LinkValues.Plus) != 0) bits |= 1;                // at 0: moving up is visible
                        if (options.EdgesBlock || (possible & LinkValues.Minus) != 0) bits |= 1 << maxPos;     // at 6: moving down is visible
                        informative[idx * n + t] = (byte)bits;
                    }
                    codeDelta[idx] += nom * LockState.Power7(t);
                    // Allowed iff pos + mn >= 0 and pos + mx <= maxPos.
                    lo[idx * n + t] = -mn;
                    hi[idx * n + t] = maxPos - mx;
                }
                moveCost[idx] = 1 + (uncertain[idx] ? options.UncertainMovePenalty : 0);
            }
        }

        var maxEdge = 1 + options.UncertainMovePenalty;
        var bucketCount = maxEdge + 1;
        var buckets = new IntStack[bucketCount];
        for (var i = 0; i < bucketCount; i++) buckets[i] = new IntStack(1024);
        var queued = 0;

        var startCode = start.Encode();
        var goalCode = LockState.SolvedCode(n);
        if (selectedPlate >= 0)
        {
            Push(startCode * n + selectedPlate, 0, ActNone);
        }
        else
        {
            for (var s = 0; s < n; s++) Push(startCode * n + s, 0, ActNone);
        }

        Span<int> digits = stackalloc int[LockConstants.MaxPlates];
        var forbidden = options.ForbiddenMoves is { Count: > 0 } f ? f : null;
        var patterns = new int[2 * n][][]; // per move idx: condition arrays [target0, pos0, target1, pos1, ...]
        if (options.BlockedPatterns is { Count: > 0 } bp)
        {
            for (var idx = 0; idx < 2 * n; idx++)
            {
                var di = idx / n;
                var m = idx % n;
                patterns[idx] = bp.Where(p => p.Plate == m && (int)p.Direction == (di == 0 ? -1 : 1))
                    .Select(p => p.Conditions.SelectMany(c => new[] { c.Target, c.Position }).ToArray()).ToArray();
            }
        }
        var wraps = options.SelectionWraps && n > 1;
        long expanded = 0;
        var d = 0;
        while (queued > 0)
        {
            var bucket = buckets[d % bucketCount];
            if (bucket.Count == 0) { d++; continue; }
            var node = bucket.Pop();
            queued--;
            if (dist[node] != d) continue; // stale entry
            expanded++;
            if ((expanded & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();

            var code = node / n;
            var sel = node - code * n;
            if (code == goalCode) return Reconstruct(node, n, dist, act, codeDelta, links, expanded, null);

            var c = code;
            for (var t = 0; t < n; t++)
            {
                digits[t] = c % LockConstants.HoleCount;
                c /= LockConstants.HoleCount;
            }

            var baseNode = code * n;
            // Selection edges.
            if (sel + 1 < n) Relax(baseNode + sel + 1, d + 1, ActIndexUp);
            else if (wraps) Relax(baseNode, d + 1, ActIndexUp);
            if (sel > 0) Relax(baseNode + sel - 1, d + 1, ActIndexDown);
            else if (wraps) Relax(baseNode + n - 1, d + 1, ActIndexDown);

            // Move edges.
            for (var di = 0; di < 2; di++)
            {
                var idx = di * n + sel;
                var ok = true;
                var b = idx * n;
                for (var t = 0; t < n; t++)
                {
                    var p = digits[t];
                    if (p < lo[b + t] || p > hi[b + t]) { ok = false; break; }
                }
                if (!ok) continue;
                var dirValue = di == 0 ? Direction.Left : Direction.Right;
                if (forbidden is not null && forbidden.Contains((code, sel, dirValue))) continue;
                if (patterns[idx] is { Length: > 0 } pats && MatchesAny(pats, digits)) continue;
                if (explore && uncertain[idx] && IsInformative(idx, digits))
                    return Reconstruct(node, n, dist, act, codeDelta, links, expanded, new Move(sel, di == 0 ? Direction.Left : Direction.Right));
                Relax((code + codeDelta[idx]) * n + sel, d + moveCost[idx], di == 0 ? ActLeft : ActRight);
            }
        }
        return null;

        static bool MatchesAny(int[][] pats, Span<int> digs)
        {
            foreach (var cond in pats)
            {
                var all = true;
                for (var k = 0; k < cond.Length && all; k += 2)
                    if (digs[cond[k]] != cond[k + 1]) all = false;
                if (all) return true;
            }
            return false;
        }

        bool IsInformative(int idx, Span<int> digs)
        {
            for (var t = 0; t < n; t++)
                if (((informative[idx * n + t] >> digs[t]) & 1) != 0) return true;
            return false;
        }

        void Relax(int target, int nd, byte action)
        {
            if (nd >= dist[target]) return;
            Push(target, nd, action);
        }

        void Push(int target, int nd, byte action)
        {
            if (nd >= ushort.MaxValue) throw new InvalidOperationException("Path cost overflow.");
            dist[target] = (ushort)nd;
            act[target] = action;
            buckets[nd % bucketCount].Push(target);
            queued++;
        }
    }

    private static SolverResult Reconstruct(int goalNode, int n, ushort[] dist, byte[] act, int[] codeDelta, LinkModel links, long expanded, Move? finalMove)
    {
        var moves = new List<Move>();
        var presses = 0;
        if (finalMove is { } fm)
        {
            moves.Add(fm);
            presses++;
        }
        var node = goalNode;
        while (dist[node] != 0)
        {
            var code = node / n;
            var sel = node - code * n;
            presses++;
            switch (act[node])
            {
                case ActIndexUp:
                    node = code * n + (sel - 1 + n) % n;
                    break;
                case ActIndexDown:
                    node = code * n + (sel + 1) % n;
                    break;
                case ActLeft:
                case ActRight:
                {
                    var di = act[node] == ActLeft ? 0 : 1;
                    moves.Add(new Move(sel, di == 0 ? Direction.Left : Direction.Right));
                    node = (code - codeDelta[di * n + sel]) * n + sel;
                    break;
                }
                default:
                    throw new InvalidOperationException("Corrupted search tree.");
            }
        }
        moves.Reverse();
        var uncertainMoves = moves.Count(m => !links.IsColumnKnown(m.Plate, m.Direction));
        return new SolverResult(moves, presses, uncertainMoves, expanded);
    }

    private (ushort[] dist, byte[] act) RentBuffers(int nodeCount)
    {
        if (_dist is not null && _act is not null && _dist.Length >= nodeCount)
        {
            var d = _dist;
            var a = _act;
            _dist = null; // guard against re-entrancy
            _act = null;
            return (d, a);
        }
        return (new ushort[nodeCount], new byte[nodeCount]);
    }

    private void ReturnBuffers(ushort[] dist, byte[] act)
    {
        if (dist.Length > CacheLimitNodes) return;
        if (_dist is null || _dist.Length < dist.Length)
        {
            _dist = dist;
            _act = act;
        }
    }

    /// <summary>Minimal growable stack of ints (bucket of the bucket queue).</summary>
    private sealed class IntStack(int capacity)
    {
        private int[] _items = new int[capacity];
        public int Count { get; private set; }

        public void Push(int value)
        {
            if (Count == _items.Length) Array.Resize(ref _items, _items.Length * 2);
            _items[Count++] = value;
        }

        public int Pop() => _items[--Count];
    }
}
