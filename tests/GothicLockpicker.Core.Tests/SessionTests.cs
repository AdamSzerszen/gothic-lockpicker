using System.Diagnostics;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;
using GothicLockpicker.Core.Session;
using GothicLockpicker.Core.Simulation;
using Xunit.Abstractions;

namespace GothicLockpicker.Core.Tests;

public class SessionTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> Configurations()
    {
        foreach (var policy in Enum.GetValues<EdgePolicy>())
        foreach (var asymmetric in new[] { false, true })
        foreach (var wraps in new[] { false, true })
        foreach (var up in new[] { 1, -1 })
            yield return [policy, asymmetric, wraps, up];
    }

    [Theory]
    [MemberData(nameof(Configurations))]
    public async Task RandomLocks_AreSolved(EdgePolicy policy, bool asymmetric, bool wraps, int upDelta)
    {
        var seed = (int)policy * 1000 + (asymmetric ? 100 : 0) + (wraps ? 10 : 0) + upDelta + 1;
        var rng = new Random(seed);
        var debugIndex = Environment.GetEnvironmentVariable("LOCK_DEBUG_INDEX") is { } dbg ? int.Parse(dbg) : -1;
        var sw = Stopwatch.StartNew();
        int totalPresses = 0, totalStrains = 0, totalReplans = 0, totalMoves = 0;
        const int count = 16;
        for (var i = 0; i < count; i++)
        {
            var plates = i == count - 1 ? 7 : 4 + i % 3; // mostly 4..6, one 7
            var cfg = LockGenerator.GenerateSolvable(rng, plates, new LockGeneratorOptions
            {
                Asymmetric = asymmetric,
                SelectionWraps = wraps,
                SelectUpDelta = upDelta,
                EdgePolicy = policy,
                CloseWhenSolved = i % 2 == 0,
                ResetOnBreak = i % 3 == 0,
            });
            var sim = new LockSimulator(cfg);
            var logger = i == debugIndex ? new TestLogger(output) : null;
            var result = await new LockpickSession(sim, sim, null, logger).RunAsync();
            Assert.True(result.Outcome == SessionOutcome.Solved, $"Lock #{i} {cfg}: {result}\n{result.LearnedLinks}\nTrue links:\n{cfg.ToLinkModel()}");
            Assert.True(sim.IsSolved);
            Assert.Equal(sim.KeyPresses, result.KeyPresses);
            Assert.Equal(sim.Breaks, result.PicksBroken);
            if (policy != EdgePolicy.StrainAndBlock) Assert.Equal(0, sim.Strains);
            Assert.Equal(upDelta, result.Navigation!.SelectUpDelta);
            totalPresses += result.KeyPresses;
            totalStrains += sim.Strains;
            totalReplans += result.Replans;
            totalMoves += sim.MovePresses;
        }
        output.WriteLine($"{count} locks: {sw.ElapsedMilliseconds} ms, avg presses {totalPresses / (double)count:0.0}, avg moves {totalMoves / (double)count:0.0}, strains {totalStrains}, replans {totalReplans}");
    }

    [Theory]
    [InlineData(EdgePolicy.BlockWholeMove)]
    [InlineData(EdgePolicy.StrainAndBlock)]
    [InlineData(EdgePolicy.ClampLinked)]
    public async Task DenseLinks_AreSolved(EdgePolicy policy)
    {
        // Dense links + many plates at edges are much harder than real locks. With StrainAndBlock a pathological lock may
        // exhaust the attempts (every risky probe strains the pick), so one failure is tolerated there.
        var rng = new Random(77 + (int)policy);
        var failures = 0;
        for (var i = 0; i < 15; i++)
        {
            var cfg = LockGenerator.GenerateSolvable(rng, 5, new LockGeneratorOptions { LinkDensity = 0.6, Asymmetric = i % 2 == 1, EdgePolicy = policy, ScrambleMoves = 60 });
            var sim = new LockSimulator(cfg);
            var logger = Environment.GetEnvironmentVariable("LOCK_DEBUG_DENSE") == i.ToString() ? new TestLogger(output) : null;
            var result = await new LockpickSession(sim, sim, new SessionOptions { MaxReplans = 6 }, logger).RunAsync();
            output.WriteLine($"#{i}: {cfg}: {result}");
            if (!result.IsSuccess) failures++;
            if (policy != EdgePolicy.StrainAndBlock)
            {
                Assert.True(result.IsSuccess, $"{cfg}: {result}{Environment.NewLine}{result.LearnedLinks}{Environment.NewLine}True:{Environment.NewLine}{cfg.ToLinkModel()}");
                Assert.Equal(0, sim.Strains);
            }
        }
        Assert.True(failures <= 1, $"{failures} failures");
    }

    [Fact]
    public async Task LearnedLinks_MatchTruth_WhereKnown()
    {
        var rng = new Random(3);
        var cfg = LockGenerator.GenerateSolvable(rng, 5, new LockGeneratorOptions { Asymmetric = true });
        var sim = new LockSimulator(cfg);
        output.WriteLine(cfg.ToString());
        output.WriteLine(cfg.ToLinkModel().ToString());
        var result = await new LockpickSession(sim, sim, null, new TestLogger(output)).RunAsync();
        Assert.True(result.IsSuccess, result.ToString());
        var truth = cfg.ToLinkModel();
        var learned = result.LearnedLinks!;
        foreach (var d in new[] { Direction.Left, Direction.Right })
        for (var m = 0; m < 5; m++)
        for (var t = 0; t < 5; t++)
        {
            Assert.True((learned.GetPossible(d, m, t) & truth.GetPossible(d, m, t)) != 0, $"{d} {m}->{t}");
        }
    }

    [Fact]
    public async Task AlreadySolved_NoKeyPresses()
    {
        var sim = new LockSimulator(new LockSimulatorConfig { InitialPositions = [3, 3, 3, 3], LeftEffects = new int[4, 4] });
        var result = await new LockpickSession(sim, sim).RunAsync();
        Assert.Equal(SessionOutcome.Solved, result.Outcome);
        Assert.Equal(0, result.KeyPresses);
    }

    [Fact]
    public async Task NotVisible_ReportsNotVisible()
    {
        var sim = new LockSimulator(new LockSimulatorConfig { InitialPositions = [1, 3, 3, 3], LeftEffects = new int[4, 4] }) { Visible = false };
        var result = await new LockpickSession(sim, sim).RunAsync();
        Assert.Equal(SessionOutcome.NotVisible, result.Outcome);
        Assert.Equal(0, sim.KeyPresses);
    }

    [Fact]
    public async Task SinglePlate_IsSolved()
    {
        var sim = new LockSimulator(new LockSimulatorConfig { InitialPositions = [6], LeftEffects = new int[1, 1] });
        var result = await new LockpickSession(sim, sim).RunAsync();
        Assert.Equal(SessionOutcome.Solved, result.Outcome);
        Assert.Equal(0, sim.Strains);
    }

    [Fact]
    public async Task Cancellation_ReturnsAborted()
    {
        var cfg = LockGenerator.GenerateSolvable(new Random(9), 6);
        var sim = new LockSimulator(cfg);
        using var cts = new CancellationTokenSource();
        sim.BeforePress = (_, s) => { if (s.KeyPresses >= 5) cts.Cancel(); };
        var result = await new LockpickSession(sim, sim).RunAsync(cts.Token);
        Assert.Equal(SessionOutcome.Aborted, result.Outcome);
        Assert.Equal(5, sim.KeyPresses);
    }

    [Fact]
    public async Task GameNotFocused_ReturnsGameNotFocused()
    {
        var cfg = LockGenerator.GenerateSolvable(new Random(10), 5);
        var sim = new LockSimulator(cfg);
        sim.BeforePress = (_, s) => { if (s.KeyPresses >= 3) s.Focused = false; };
        var result = await new LockpickSession(sim, sim).RunAsync();
        Assert.Equal(SessionOutcome.GameNotFocused, result.Outcome);
    }

    [Fact]
    public async Task Unsolvable_IsReported()
    {
        var left = new int[2, 2];
        left[0, 1] = -1;
        left[1, 0] = -1;
        var sim = new LockSimulator(new LockSimulatorConfig { InitialPositions = [2, 3], LeftEffects = left });
        var result = await new LockpickSession(sim, sim).RunAsync();
        Assert.Equal(SessionOutcome.Unsolvable, result.Outcome);
        Assert.Equal(0, sim.Strains);
    }

    [Fact]
    public async Task SelectionNotReported_AssumesUpIsPlusOne_AndSolves()
    {
        // Without a reported selection the session assumes SelectUp = +1 and homes the selection to plate 0.
        var cfg = LockGenerator.GenerateSolvable(new Random(20), 5) with { ReportSelection = false };
        var sim = new LockSimulator(cfg);
        var result = await new LockpickSession(sim, sim).RunAsync();
        Assert.Equal(SessionOutcome.Solved, result.Outcome);
        Assert.Equal(0, sim.Strains);
    }

    [Theory]
    [InlineData(EdgePolicy.BlockWholeMove, 1)]
    [InlineData(EdgePolicy.StrainAndBlock, 1)]
    [InlineData(EdgePolicy.ClampLinked, 1)]
    [InlineData(EdgePolicy.BlockWholeMove, -1)]
    [InlineData(EdgePolicy.StrainAndBlock, -1)]
    [InlineData(EdgePolicy.ClampLinked, -1)]
    public async Task InvertedMoveKeys_AreLearned_AndLocksSolved(EdgePolicy policy, int guess)
    {
        // The real game: MoveRight slides the plate, so the pin index DECREASES. guess +1 = wrong initial assumption.
        var rng = new Random(4242 + (int)policy);
        for (var i = 0; i < 12; i++)
        {
            var cfg = LockGenerator.GenerateSolvable(rng, 4 + i % 4, new LockGeneratorOptions { Asymmetric = i % 2 == 1, EdgePolicy = policy })
                with { MoveRightDelta = -1 };
            var sim = new LockSimulator(cfg);
            var dbg = Environment.GetEnvironmentVariable("LOCK_DEBUG_INDEX") == i.ToString() ? new TestLogger(output) : null;
            var result = await new LockpickSession(sim, sim, new SessionOptions { MoveRightDeltaGuess = guess }, dbg).RunAsync();
            Assert.True(result.Outcome == SessionOutcome.Solved, $"Lock #{i} {cfg}: {result}\n{result.LearnedLinks}\nTrue links:\n{cfg.ToLinkModel()}");
            // A wrong guess may push a plate into its own edge before the direction is known; a right one never strains.
            if (policy != EdgePolicy.StrainAndBlock && guess < 0) Assert.Equal(0, sim.Strains);
        }
    }

    [Fact]
    public async Task RealGameLock_FromLiveLog_IsSolved()
    {
        // Lock from the first live test (GeForce NOW, 2026-12-17): 6 plates, layout [1 1 3 3 2 0], D lowers the pin index.
        // One-way links seen in the log (pressing D = index-space Left): P2 -> P5, P3 -> P2, P4 -> P3 + P5, P5 -> P4, all
        // in the opposite direction; P0 and P1 independent. A linked plate pushed past an edge breaks the pick.
        var left = new int[6, 6];
        left[2, 5] = 1;
        left[3, 2] = 1;
        left[4, 3] = 1;
        left[4, 5] = 1;
        left[5, 4] = 1;
        var cfg = new LockSimulatorConfig
        {
            InitialPositions = [1, 1, 3, 3, 2, 0],
            LeftEffects = left,
            MoveRightDelta = -1,
            EdgePolicy = EdgePolicy.StrainAndBlock,
            StrainsBeforeBreak = 1,
            CloseWhenSolved = true,
            LatencyMs = 0,
        };
        var sim = new LockSimulator(cfg);
        var result = await new LockpickSession(sim, sim, null, new TestLogger(output)).RunAsync();
        Assert.True(result.Outcome == SessionOutcome.Solved, $"{result}\n{result.LearnedLinks}");
        Assert.True(result.PicksBroken <= 3, $"{result.PicksBroken} picks broke");
    }

    [Fact]
    public async Task RealGameLock_WithRearPlateMisreading_IsSolved()
    {
        // Second live test: at [1 1 3 1 1 4] the move P2:L showed P5 staying at 4 although P2 -> P5 had worked three times.
        // Suspected misreading: the rear plate at 5 is read as 4 while the plate in front of it sits at 1.
        var cfg = RealGameLockConfig();
        var sim = new LockSimulator(cfg)
        {
            DistortReading = p => { if (p[5] == 5 && p[4] == 1) p[5] = 4; return p; },
        };
        var options = new SessionOptions { MoveRightDeltaGuess = -1 };
        var result = await new LockpickSession(sim, sim, options, new TestLogger(output)).RunAsync();
        Assert.True(result.Outcome == SessionOutcome.Solved, $"{result}\n{result.LearnedLinks}");
    }

    /// <summary>Chest from 2026-12-20: two blocked probes broke a pick unnoticed and the next move hit the wrong plate.</summary>
    private static LockSimulatorConfig BrokenPickChest(bool resetOnBreak)
    {
        var left = new int[5, 5];
        left[0, 1] = -1;
        left[0, 2] = -1;
        left[0, 4] = 1;
        left[2, 3] = -1;
        left[2, 4] = -1;
        left[4, 3] = 1;
        return new LockSimulatorConfig
        {
            InitialPositions = [0, 1, 3, 0, 0],
            LeftEffects = left,
            MoveRightDelta = -1,
            EdgePolicy = EdgePolicy.StrainAndBlock,
            StrainsBeforeBreak = 2,
            ResetOnBreak = resetOnBreak,
            BreakAnimationMs = 900,
            IgnoresFirstMoveAfterBreak = true,
            CounterReadableOnlyAfterBreak = true,
            CloseWhenSolved = true,
        };
    }

    [Fact]
    public async Task KeyIgnoredAfterPickBreak_IsNotLearnedAsABlock()
    {
        // Chest from 2026-12-20 11:11: the pick broke, the next press was swallowed and became a link that does not exist.
        var left = new int[5, 5];
        left[0, 3] = -1;
        left[1, 4] = -1;
        left[2, 4] = 1;
        left[3, 0] = 0;
        left[3, 1] = -1;
        left[3, 2] = 1;
        left[3, 4] = 1;
        var cfg = new LockSimulatorConfig
        {
            InitialPositions = [5, 2, 1, 0, 6], LeftEffects = left, MoveRightDelta = -1, EdgePolicy = EdgePolicy.StrainAndBlock,
            ResetOnBreak = true, BreakAnimationMs = 700, IgnoresFirstMoveAfterBreak = true, CloseWhenSolved = true,
        };
        var sim = new LockSimulator(cfg);
        var result = await new LockpickSession(sim, sim, GameOptions(), new TestLogger(output)).RunAsync();
        Assert.True(result.Outcome == SessionOutcome.Solved, $"{result}\n{result.LearnedLinks}");
        Assert.True(sim.Breaks >= 1, "the scenario needs a break");
        Assert.Equal(0, result.Replans);
        var truth = cfg.ToLinkModel();
        for (var m = 0; m < 5; m++)
        for (var t = 0; t < 5; t++)
            if (m != t) Assert.Equal(truth.GetEffect(Direction.Right, m, t), result.LearnedLinks!.GetEffect(Direction.Right, m, t));
        output.WriteLine($"presses {result.KeyPresses}, breaks {sim.Breaks}");
    }

    /// <summary>The options of the real game with the waiting times scaled down for the simulator.</summary>
    private static SessionOptions GameOptions() => SessionOptions.FromSettings(new AppSettings()) with
    {
        EffectTimeoutMs = 20, EffectPollIntervalMs = 2, AfterBreakSettleMs = 1, MoveSettleMs = 0, SelectSettleMs = 0, PostEffectSettleMs = 0, ResetSettleMs = 0,
    };

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task PickBreak_WithAnimation_UnreadableCounter_IsNoticed(bool resetOnBreak, bool mirrored)
    {
        var sim = new LockSimulator(BrokenPickChest(resetOnBreak));
        var result = await new LockpickSession(sim, sim, GameOptions() with { AssumeMirroredLinks = mirrored }, new TestLogger(output)).RunAsync();
        Assert.True(result.Outcome == SessionOutcome.Solved, $"{result}\n{result.LearnedLinks}");
        Assert.Equal(0, result.Replans); // nothing was learned about a wrong plate
        output.WriteLine($"presses {result.KeyPresses}, breaks {sim.Breaks}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameOptions_SolveRandomLocks_AlsoWhenNotMirrored(bool asymmetric)
    {
        var rng = new Random(asymmetric ? 2 : 1);
        int mirroredPresses = 0, plainPresses = 0, mirroredBreaks = 0, plainBreaks = 0;
        var runs = int.TryParse(Environment.GetEnvironmentVariable("LOCK_RUNS"), out var n) ? n : 30;
        var configs = Enumerable.Range(0, runs).Select(i => LockGenerator.GenerateSolvable(rng, 4 + i % 3, new LockGeneratorOptions
        {
            Asymmetric = asymmetric, EdgePolicy = EdgePolicy.StrainAndBlock, ResetOnBreak = i % 2 == 0, LinkDensity = 0.25,
            CloseWhenSolved = true, RandomInitialSelection = false,
        }) with { BreakAnimationMs = 650, IgnoresFirstMoveAfterBreak = i % 3 != 0, CounterReadableOnlyAfterBreak = i % 4 < 2, MoveRightDelta = -1 }).ToList();
        // Independent locks that mostly wait for break animations: a few at a time.
        await Parallel.ForEachAsync(Enumerable.Range(0, runs), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (i, _) =>
        {
            var cfg = configs[i];
            foreach (var mirror in new[] { true, false })
            {
                var sim = new LockSimulator(cfg);
                var options = GameOptions() with { AssumeMirroredLinks = mirror, EffectTimeoutMs = 4, EffectPollIntervalMs = 1 };
                var result = await new LockpickSession(sim, sim, options).RunAsync();
                // The lock counts, not the report: a lock that is not mirrored may open on a move that was expected to do something else.
                Assert.True(sim.IsSolved, $"#{i} mirror={mirror} {cfg}: {result}\n{result.LearnedLinks}\n{cfg.ToLinkModel()}");
                if (!asymmetric) Assert.Equal(SessionOutcome.Solved, result.Outcome);
                Interlocked.Add(ref mirror ? ref mirroredPresses : ref plainPresses, result.KeyPresses);
                Interlocked.Add(ref mirror ? ref mirroredBreaks : ref plainBreaks, sim.Breaks);
            }
        });
        output.WriteLine($"{runs} locks: mirrored {mirroredPresses / (double)runs:0.0} presses, {mirroredBreaks} breaks; separate {plainPresses / (double)runs:0.0} presses, {plainBreaks} breaks");
        if (!asymmetric) Assert.True(mirroredPresses < plainPresses);
    }

    private static LockSimulatorConfig RealGameLockConfig()
    {
        var left = new int[6, 6];
        left[2, 5] = 1;
        left[3, 2] = 1;
        left[4, 3] = 1;
        left[4, 5] = 1;
        left[5, 4] = 1;
        return new LockSimulatorConfig
        {
            InitialPositions = [1, 1, 3, 3, 2, 0],
            LeftEffects = left,
            MoveRightDelta = -1,
            EdgePolicy = EdgePolicy.StrainAndBlock,
            StrainsBeforeBreak = 1,
            CloseWhenSolved = true,
        };
    }

    [Fact]
    public async Task KnownMoveDirection_FromOptions_IsUsed()
    {
        var cfg = LockGenerator.GenerateSolvable(new Random(77), 5) with { MoveRightDelta = -1 };
        var sim = new LockSimulator(cfg);
        var result = await new LockpickSession(sim, sim, new SessionOptions { MoveRightDelta = -1 }).RunAsync();
        Assert.Equal(SessionOutcome.Solved, result.Outcome);
    }

    [Fact]
    public async Task SelectionNotReported_WithKnownNavigationOption_Solves()
    {
        var cfg = LockGenerator.GenerateSolvable(new Random(21), 5) with { ReportSelection = false, SelectUpDelta = -1 };
        var sim = new LockSimulator(cfg);
        var result = await new LockpickSession(sim, sim, new SessionOptions { SelectUpDelta = -1, SelectionWraps = false }).RunAsync();
        Assert.Equal(SessionOutcome.Solved, result.Outcome);
    }

    [Fact]
    public async Task WrongPriorLinks_LockResetsAfterBreak_StillSolves()
    {
        // True links: P0 Right pushes P1 right; P1 starts at 6, so P0 Right strains (StrainAndBlock) and the pick breaks at once.
        // The wrong prior claims P0 Right pushes P1 LEFT, which makes "P0 Right" the cheapest first move.
        var left = new int[2, 2];
        left[0, 1] = -1; // mirror: Right -> +1
        var cfg = new LockSimulatorConfig
        {
            InitialPositions = [2, 6],
            LeftEffects = left,
            EdgePolicy = EdgePolicy.StrainAndBlock,
            StrainsBeforeBreak = 1,
            InitialSelectedPlate = 0,
            ResetOnBreak = true,
        };
        var sim = new LockSimulator(cfg);
        var wrongLeft = new int[2, 2];
        wrongLeft[0, 1] = 1; // prior: Right -> -1 (wrong)
        var prior = LinkModel.FromMatrices(wrongLeft);
        var result = await new LockpickSession(sim, sim, new SessionOptions { InitialLinks = prior, SelectUpDelta = 1, SelectionWraps = false }, new TestLogger(output)).RunAsync();
        Assert.Equal(SessionOutcome.Solved, result.Outcome);
        Assert.True(sim.Breaks >= 1);
        Assert.True(result.Replans >= 1);
        Assert.Equal(sim.Breaks, result.PicksBroken);
    }

    /// <summary>Lock where the cheapest plan (under a wrong prior) strains the pick on its first move.</summary>
    private static (LockSimulatorConfig Cfg, LinkModel Prior) StrainingScenario(bool resetOnBreak, int? lockpicks)
    {
        var left = new int[2, 2];
        left[0, 1] = -1; // truth: P0 Right pushes P1 right; P1 sits at 6
        var wrongLeft = new int[2, 2];
        wrongLeft[0, 1] = 1; // prior: P0 Right pushes P1 left (wrong)
        var cfg = new LockSimulatorConfig
        {
            InitialPositions = [2, 6],
            LeftEffects = left,
            EdgePolicy = EdgePolicy.StrainAndBlock,
            StrainsBeforeBreak = 1,
            InitialSelectedPlate = 0,
            ResetOnBreak = resetOnBreak,
            InitialLockpicks = lockpicks,
        };
        return (cfg, LinkModel.FromMatrices(wrongLeft));
    }

    [Theory]
    [InlineData(false, 99)]
    [InlineData(true, 99)]
    [InlineData(false, null)]
    [InlineData(true, null)]
    public async Task PickBreak_WithAndWithoutReset_IsHandled(bool resetOnBreak, int? lockpicks)
    {
        var (cfg, prior) = StrainingScenario(resetOnBreak, lockpicks);
        var sim = new LockSimulator(cfg);
        var options = new SessionOptions { InitialLinks = prior, SelectUpDelta = 1, SelectionWraps = false };
        var result = await new LockpickSession(sim, sim, options, new TestLogger(output)).RunAsync();
        Assert.Equal(SessionOutcome.Solved, result.Outcome);
        Assert.True(sim.Breaks >= 1);
        Assert.Equal(lockpicks is null ? 0 : sim.Breaks, result.PicksBroken);
        Assert.Equal(lockpicks is null ? null : lockpicks - sim.Breaks, result.LockpicksRemaining);
        // The strain taught the real link.
        Assert.Equal(1, result.LearnedLinks!.GetEffect(Direction.Right, 0, 1));
    }

    [Fact]
    public void PickBreak_WithoutReset_StateIsKept()
    {
        var (cfg, _) = StrainingScenario(resetOnBreak: false, lockpicks: 10);
        var sim = new LockSimulator(cfg);
        sim.Press(GameKey.MoveRight); // P0 Right with P1 at 6: strain -> break
        Assert.Equal(1, sim.Breaks);
        Assert.Equal(9, sim.LockpicksRemaining);
        Assert.Equal(new LockState(2, 6), sim.State);
        Assert.Equal(9, sim.Snapshot().LockpicksRemaining);

        var (cfg2, _) = StrainingScenario(resetOnBreak: true, lockpicks: 10);
        var sim2 = new LockSimulator(cfg2);
        sim2.Press(GameKey.MoveLeft);  // P0 Left: [1, 5]
        sim2.Press(GameKey.MoveRight); // back to [2, 6]
        sim2.Press(GameKey.MoveRight); // strain -> break -> reset to the initial [2, 6]
        Assert.Equal(new LockState(2, 6), sim2.State);
        Assert.Equal(1, sim2.Breaks);
    }

    [Fact]
    public async Task OutOfLockpicks_StopsTheSession()
    {
        var (cfg, prior) = StrainingScenario(resetOnBreak: false, lockpicks: 1);
        var sim = new LockSimulator(cfg);
        var options = new SessionOptions { InitialLinks = prior, SelectUpDelta = 1, SelectionWraps = false };
        var result = await new LockpickSession(sim, sim, options).RunAsync();
        Assert.Equal(SessionOutcome.OutOfLockpicks, result.Outcome);
        Assert.Equal(1, sim.Breaks);

        var empty = new LockSimulator(cfg with { InitialLockpicks = 0 });
        var r2 = await new LockpickSession(empty, empty).RunAsync();
        Assert.Equal(SessionOutcome.OutOfLockpicks, r2.Outcome);
        Assert.Equal(0, r2.KeyPresses);
    }

    [Fact]
    public async Task WrongPriorLinks_Random_AreRecovered()
    {
        var rng = new Random(31);
        var solved = 0;
        const int count = 30;
        for (var i = 0; i < count; i++)
        {
            var cfg = LockGenerator.GenerateSolvable(rng, 5, new LockGeneratorOptions { EdgePolicy = (EdgePolicy)(i % 3), Asymmetric = true });
            var wrong = LockGenerator.GenerateSolvable(rng, 5, new LockGeneratorOptions { Asymmetric = true }).ToLinkModel();
            var sim = new LockSimulator(cfg);
            var result = await new LockpickSession(sim, sim, new SessionOptions { InitialLinks = wrong, MaxReplans = 10 }).RunAsync();
            if (result.IsSuccess) solved++;
            else output.WriteLine($"#{i}: {result}");
        }
        output.WriteLine($"Recovered from wrong prior links: {solved}/{count}");
        Assert.True(solved >= count * 0.8, $"only {solved}/{count}");
    }

    [Fact]
    public async Task ProgressEvents_CoverPhases_AndEndWithDone()
    {
        var cfg = LockGenerator.GenerateSolvable(new Random(40), 4);
        var sim = new LockSimulator(cfg);
        var session = new LockpickSession(sim, sim);
        var events = new List<SessionEvent>();
        session.Progress += (_, e) => events.Add(e);
        var result = await session.RunAsync();
        Assert.True(result.IsSuccess);
        var phases = events.Select(e => e.Phase).ToHashSet();
        Assert.Contains(SessionPhase.Reading, phases);
        Assert.Contains(SessionPhase.CalibratingNavigation, phases);
        Assert.Contains(SessionPhase.Probing, phases);
        Assert.Contains(SessionPhase.Solving, phases);
        Assert.Equal(SessionPhase.Done, events[^1].Phase);
        Assert.Same(result, events[^1].Result);
        Assert.All(events.Where(e => e.Phase == SessionPhase.Probing), e => Assert.NotNull(e.Links));
    }

    [Fact]
    public async Task RunTwice_Throws()
    {
        var sim = new LockSimulator(new LockSimulatorConfig { InitialPositions = [3, 3], LeftEffects = new int[2, 2] });
        var session = new LockpickSession(sim, sim);
        await session.RunAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync());
    }

    [Fact]
    public async Task ProgressHandlerException_DoesNotBreakSession()
    {
        var sim = new LockSimulator(LockGenerator.GenerateSolvable(new Random(41), 4));
        var session = new LockpickSession(sim, sim);
        session.Progress += (_, _) => throw new InvalidOperationException("UI bug");
        Assert.True((await session.RunAsync()).IsSuccess);
    }

    [Fact]
    public void SessionOptions_FromSettings()
    {
        var o = SessionOptions.FromSettings(new AppSettings { MaxReplans = 7, CloudStreaming = true });
        Assert.Equal(7, o.MaxReplans);
        Assert.Equal(600, o.MoveSettleMs);
        Assert.Equal(300, o.SelectSettleMs);
        Assert.Equal(1500, o.EffectTimeoutMs);
        var local = SessionOptions.FromSettings(new AppSettings { CloudStreaming = false, MoveDelayMs = 120 });
        Assert.Equal(120, local.MoveSettleMs);
        Assert.True(local.EffectTimeoutMs > 0);
    }

    [Theory]
    [InlineData(EdgePolicy.BlockWholeMove, false, 1, 5)]
    [InlineData(EdgePolicy.ClampLinked, true, -1, 4)]
    [InlineData(EdgePolicy.StrainAndBlock, false, -1, 5)]
    public async Task Latency_WaitsForEffect_AndSolves(EdgePolicy policy, bool wraps, int upDelta, int plates)
    {
        // Emulates cloud streaming: every key press reaches the game 25 ms later, so an immediate reading shows the old state.
        var rng = new Random(100 + plates + (int)policy);
        var options = new SessionOptions { EffectTimeoutMs = 300, EffectPollIntervalMs = 3, MoveSettleMs = 5, SelectSettleMs = 2 };
        for (var i = 0; i < 2; i++)
        {
            var cfg = LockGenerator.GenerateSolvable(rng, plates, new LockGeneratorOptions
            {
                EdgePolicy = policy, SelectionWraps = wraps, SelectUpDelta = upDelta, Asymmetric = i == 1, CloseWhenSolved = i == 0,
            }) with { LatencyMs = 25 };
            var sim = new LockSimulator(cfg);
            var sw = Stopwatch.StartNew();
            var result = await new LockpickSession(sim, sim, options, new TestLogger(output, Microsoft.Extensions.Logging.LogLevel.Information)).RunAsync();
            sim.Flush();
            output.WriteLine($"{cfg}: {result} in {sw.ElapsedMilliseconds} ms");
            Assert.Equal(SessionOutcome.Solved, result.Outcome);
            Assert.True(sim.IsSolved);
            Assert.Equal(upDelta, result.Navigation!.SelectUpDelta);
            if (policy != EdgePolicy.StrainAndBlock) Assert.Equal(0, sim.Strains);
        }
    }

    [Fact]
    public async Task Latency_LostFirstSelectionPress_IsRetriedDuringCalibration()
    {
        // The first SelectUp press is swallowed (lost input); a single "no change" must not be taken as "at the edge".
        var cfg = LockGenerator.GenerateSolvable(new Random(55), 4) with { InitialSelectedPlate = 2, SelectUpDelta = 1 };
        var swallowed = false;
        var inner = new LockSimulator(cfg);
        var sink = new DelegateSink((key, ct) =>
        {
            if (!swallowed && key == GameKey.SelectUp) { swallowed = true; return Task.CompletedTask; }
            return inner.PressAsync(key, ct);
        });
        var result = await new LockpickSession(inner, sink, new SessionOptions(), new TestLogger(output)).RunAsync();
        Assert.Equal(SessionOutcome.Solved, result.Outcome);
        Assert.Equal(1, result.Navigation!.SelectUpDelta);
    }

    private sealed class DelegateSink(Func<GameKey, CancellationToken, Task> press) : IInputSink
    {
        public Task PressAsync(GameKey key, CancellationToken ct) => press(key, ct);
    }
}
