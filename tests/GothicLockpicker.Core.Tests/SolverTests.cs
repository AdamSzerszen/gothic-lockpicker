using System.Diagnostics;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;
using GothicLockpicker.Core.Simulation;
using GothicLockpicker.Core.Solving;
using Xunit.Abstractions;

namespace GothicLockpicker.Core.Tests;

public class SolverTests(ITestOutputHelper output)
{
    private static readonly SolverOptions Pure = new() { UncertainMovePenalty = 0 };

    [Fact]
    public void AlreadySolved_ReturnsEmptyPlan()
    {
        var res = new LockSolver().SolveDetailed(LockState.Solved(4), 2, new LinkModel(4), Pure);
        Assert.NotNull(res);
        Assert.Empty(res.Moves);
        Assert.Equal(0, res.KeyPresses);
    }

    [Fact]
    public void IndependentPlates_HandMade()
    {
        var links = LinkModel.FromMatrices(new int[3, 3]);
        // P0 at 1 (needs 2x Right), P1 ok, P2 at 4 (needs 1x Left). Start selected P0.
        var res = new LockSolver().SolveDetailed(new LockState(1, 3, 4), 0, links, Pure)!;
        Assert.Equal([new Move(0, Direction.Right), new Move(0, Direction.Right), new Move(2, Direction.Left)], res.Moves);
        Assert.Equal(2 + 2 + 1, res.KeyPresses);
    }

    [Fact]
    public void LinkedPlates_HandMade()
    {
        // P0 Right also moves P1 right (mirror: P0 Left moves P1 left).
        var left = new int[2, 2];
        left[0, 1] = -1;
        var links = LinkModel.FromMatrices(left);
        // [2,2]: one P0 Right fixes both.
        var res = new LockSolver().SolveDetailed(new LockState(2, 2), 0, links, Pure)!;
        Assert.Equal([new Move(0, Direction.Right)], res.Moves);
        Assert.Equal(1, res.KeyPresses);
    }

    [Fact]
    public void WrapAround_ReducesSwitchCost()
    {
        var links = LinkModel.FromMatrices(new int[6, 6]);
        var start = new LockState(3, 3, 3, 3, 3, 4);
        var noWrap = new LockSolver().SolveDetailed(start, 0, links, Pure)!;
        var wrap = new LockSolver().SolveDetailed(start, 0, links, Pure with { SelectionWraps = true })!;
        Assert.Equal(6, noWrap.KeyPresses);
        Assert.Equal(2, wrap.KeyPresses);
    }

    [Fact]
    public void UnknownSelection_StartsAnywhere()
    {
        var links = LinkModel.FromMatrices(new int[5, 5]);
        var res = new LockSolver().SolveDetailed(new LockState(3, 3, 3, 3, 2), -1, links, Pure)!;
        Assert.Equal(1, res.KeyPresses);
    }

    [Fact]
    public void Unsolvable_ReturnsNull()
    {
        // Each plate drags the other along: the difference P0-P1 is invariant.
        var left = new int[2, 2];
        left[0, 1] = -1;
        left[1, 0] = -1;
        var links = LinkModel.FromMatrices(left);
        Assert.Null(new LockSolver().Solve(new LockState(2, 3), 0, links, Pure));
    }

    [Fact]
    public void BlockedByEdges_ReturnsNull()
    {
        // P0 Right moves P1 right, P0 Left moves P1 left. Moves of P1 move P0 the opposite way.
        // From [3, 6]... a configuration where reaching the target would require leaving the range.
        var left = new int[2, 2];
        left[0, 1] = -1; // P0 L -> P1 L, P0 R -> P1 R
        left[1, 0] = 1;  // P1 L -> P0 R, P1 R -> P0 L
        var links = LinkModel.FromMatrices(left);
        // Sum P0+P1 is invariant under P1 moves; P0 moves change both by the same amount. Check solver agrees with brute force.
        var solver = new LockSolver();
        for (var code = 0; code < LockState.StateCount(2); code++)
        {
            var s = LockState.Decode(code, 2);
            var expected = BruteForce(s, 0, links, wraps: false);
            var got = solver.SolveDetailed(s, 0, links, Pure);
            Assert.Equal(expected, got?.KeyPresses);
        }
    }

    [Fact]
    public void ConservativeMode_AvoidsUncertainEdgeMoves()
    {
        // P0 Right: effect on P1 unknown; P1 is at 6. Conservative must not push P0 right while P1 is at the edge.
        var links = new LinkModel(2);
        links.SetEffect(Direction.Left, 0, 1, 0);
        links.SetEffect(Direction.Left, 1, 0, 0);
        links.SetEffect(Direction.Right, 1, 0, 0);
        var start = new LockState(2, 6);
        var res = new LockSolver().SolveDetailed(start, 0, links, new SolverOptions { Conservative = true })!;
        Assert.NotNull(res);
        var first = res.Moves.First(m => m.Plate == 0 && m.Direction == Direction.Right);
        var idx = res.Moves.ToList().IndexOf(first);
        var state = start;
        for (var i = 0; i < idx; i++) state = links.Apply(state, res.Moves[i])!;
        Assert.NotEqual(6, state[1]);
    }

    [Fact]
    public void Penalty_PrefersKnownMoves()
    {
        // P0 can be fixed via P0 Right (unknown column) or via P1 Right (known; moves P0 right too, P1 must come back).
        var links = new LinkModel(2);
        links.SetEffect(Direction.Right, 1, 0, 1);
        links.SetEffect(Direction.Left, 1, 0, 0);
        var res = new LockSolver().SolveDetailed(new LockState(2, 3), 1, links, new SolverOptions { UncertainMovePenalty = 10 })!;
        Assert.Equal(0, res.UncertainMoves);
        var fast = new LockSolver().SolveDetailed(new LockState(2, 3), 1, links, new SolverOptions { UncertainMovePenalty = 0 })!;
        Assert.True(fast.KeyPresses <= res.KeyPresses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Optimal_ComparedToBruteForce_OnTinyLocks(bool wraps)
    {
        var rng = new Random(wraps ? 11 : 7);
        var solver = new LockSolver();
        var solvedCount = 0;
        for (var iter = 0; iter < 300; iter++)
        {
            var n = rng.Next(1, 5);
            var cfg = RandomLinks(rng, n, asymmetric: rng.Next(2) == 0);
            var links = cfg.ToLinkModel();
            var start = new LockState(Enumerable.Range(0, n).Select(_ => rng.Next(7)));
            var sel = rng.Next(n);
            var expected = BruteForce(start, sel, links, wraps);
            var res = solver.SolveDetailed(start, sel, links, Pure with { SelectionWraps = wraps });
            Assert.Equal(expected, res?.KeyPresses);
            if (res is not null)
            {
                solvedCount++;
                AssertPlanValid(start, sel, links, res, wraps);
            }
        }
        output.WriteLine($"{solvedCount}/300 tiny locks solvable");
        Assert.True(solvedCount > 50);
    }

    [Theory]
    [InlineData(4, 1500, false)]
    [InlineData(5, 500, true)]
    [InlineData(6, 250, false)]
    [InlineData(7, 10, true)]
    public void RandomSolvableLocks_AreSolvedWithValidPlans(int plates, int count, bool asymmetric)
    {
        var rng = new Random(plates * 1000 + count);
        var solver = new LockSolver();
        var sw = Stopwatch.StartNew();
        long solveTicks = 0;
        var maxPresses = 0;
        for (var i = 0; i < count; i++)
        {
            var wraps = rng.Next(2) == 0;
            var cfg = LockGenerator.GenerateSolvable(rng, plates, new LockGeneratorOptions { Asymmetric = asymmetric, SelectionWraps = wraps });
            var links = cfg.ToLinkModel();
            var start = new LockState(cfg.InitialPositions);
            var t0 = Stopwatch.GetTimestamp();
            var res = solver.SolveDetailed(start, cfg.InitialSelectedPlate, links, Pure with { SelectionWraps = wraps });
            solveTicks += Stopwatch.GetTimestamp() - t0;
            Assert.NotNull(res);
            AssertPlanValid(start, cfg.InitialSelectedPlate, links, res, wraps);
            maxPresses = Math.Max(maxPresses, res.KeyPresses);

            // Execute the concrete keys on the simulator: must solve without any strain.
            var sim = new LockSimulator(cfg);
            var plan = MovePlanner.Build(res.Moves, cfg.InitialSelectedPlate, plates, new NavigationModel(cfg.SelectUpDelta, wraps));
            foreach (var key in plan.Keys) sim.Press(key);
            Assert.True(sim.IsSolved, $"Lock {cfg} not solved by plan {plan}");
            Assert.Equal(0, sim.Strains);
            Assert.Equal(res.KeyPresses, plan.KeyPresses);
        }
        output.WriteLine($"{count} locks with {plates} plates: total {sw.ElapsedMilliseconds} ms, solver {solveTicks * 1000 / Stopwatch.Frequency} ms, max presses {maxPresses}");
    }

    [Fact]
    public void SevenPlates_WorstCaseIsFast()
    {
        // Unreachable goal forces exploration of the whole reachable space.
        var rng = new Random(5);
        var cfg = LockGenerator.GenerateSolvable(rng, 7, new LockGeneratorOptions { LinkDensity = 0.3 });
        var links = cfg.ToLinkModel();
        var solver = new LockSolver();
        solver.Solve(new LockState(cfg.InitialPositions), 0, links, Pure); // warm-up
        var sw = Stopwatch.StartNew();
        var res = solver.SolveDetailed(new LockState(cfg.InitialPositions), 0, links, Pure);
        var elapsed = sw.ElapsedMilliseconds;
        Assert.NotNull(res);

        // Fully independent plates (biggest reachable space) at maximal distance.
        var free = LinkModel.FromMatrices(new int[7, 7]);
        sw.Restart();
        var res2 = solver.SolveDetailed(new LockState(0, 6, 0, 6, 0, 6, 0), 3, free, Pure)!;
        var elapsed2 = sw.ElapsedMilliseconds;
        Assert.Equal(21 + 6 + 3, res2.KeyPresses); // 21 moves + switches (3 down to P0, then 6 up)
        output.WriteLine($"7 plates: random lock {elapsed} ms ({res.NodesExpanded} nodes), independent far lock {elapsed2} ms ({res2.NodesExpanded} nodes)");
        Assert.True(elapsed2 < 3000, $"7-plate solve took {elapsed2} ms");
    }

    [Fact]
    public void Cancellation_IsHonoured()
    {
        var free = LinkModel.FromMatrices(new int[7, 7]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => new LockSolver().Solve(new LockState(0, 6, 0, 6, 0, 6, 0), 3, free, Pure, cts.Token));
    }

    internal static void AssertPlanValid(LockState start, int sel, LinkModel links, SolverResult res, bool wraps)
    {
        var state = start;
        var presses = 0;
        var current = sel;
        foreach (var m in res.Moves)
        {
            presses += NavigationModel.SwitchCost(current, m.Plate, start.PlateCount, wraps) + 1;
            current = m.Plate;
            var next = links.Apply(state, m);
            Assert.NotNull(next); // never out of range
            state = next;
        }
        Assert.True(state.IsSolved);
        Assert.Equal(res.KeyPresses, presses);
    }

    internal static LockSimulatorConfig RandomLinks(Random rng, int n, bool asymmetric)
    {
        int[,] Matrix()
        {
            var m = new int[n, n];
            for (var i = 0; i < n; i++)
            for (var j = 0; j < n; j++)
                if (i != j && rng.NextDouble() < 0.4) m[i, j] = rng.Next(2) == 0 ? -1 : 1;
            return m;
        }
        return new LockSimulatorConfig { InitialPositions = new int[n], LeftEffects = Matrix(), RightEffects = asymmetric ? Matrix() : null };
    }

    /// <summary>Independent reference: plain BFS with one node per (positions, selection), one edge per key press.</summary>
    internal static int? BruteForce(LockState start, int sel, LinkModel links, bool wraps)
    {
        var n = start.PlateCount;
        var seen = new HashSet<(int, int)>();
        var queue = new Queue<(LockState S, int Sel, int D)>();
        queue.Enqueue((start, sel, 0));
        seen.Add((start.Encode(), sel));
        while (queue.Count > 0)
        {
            var (s, cur, d) = queue.Dequeue();
            if (s.IsSolved) return d;
            var next = new List<(LockState, int)>();
            foreach (var step in new[] { 1, -1 })
            {
                var t = cur + step;
                if (t < 0 || t >= n)
                {
                    if (!wraps || n == 1) continue;
                    t = (t + n) % n;
                }
                next.Add((s, t));
            }
            foreach (var dir in new[] { Direction.Left, Direction.Right })
            {
                var p = s.ToArray();
                var ok = true;
                for (var j = 0; j < n; j++)
                {
                    p[j] += links.GetEffect(dir, cur, j)!.Value;
                    if (p[j] < 0 || p[j] > 6) ok = false;
                }
                if (ok) next.Add((new LockState(p), cur));
            }
            foreach (var (ns, nsel) in next)
                if (seen.Add((ns.Encode(), nsel))) queue.Enqueue((ns, nsel, d + 1));
        }
        return null;
    }
}
