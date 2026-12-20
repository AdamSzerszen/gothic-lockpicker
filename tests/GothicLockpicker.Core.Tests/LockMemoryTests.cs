using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Memory;
using GothicLockpicker.Core.Model;
using GothicLockpicker.Core.Session;
using GothicLockpicker.Core.Simulation;
using Xunit.Abstractions;

namespace GothicLockpicker.Core.Tests;

public sealed class LockMemoryTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "GothicLockpicker.Core.Tests", Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_dir, "locks.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private static SessionOptions Options(ILockMemory memory) => SessionOptions.FromSettings(new AppSettings()) with
    {
        Memory = memory, EffectTimeoutMs = 4, EffectPollIntervalMs = 1, AfterBreakSettleMs = 1,
        MoveSettleMs = 0, SelectSettleMs = 0, PostEffectSettleMs = 0, ResetSettleMs = 0,
    };

    private static LockSimulatorConfig RandomLock(Random rng, int plates, bool asymmetric = false) =>
        LockGenerator.GenerateSolvable(rng, plates, new LockGeneratorOptions
        {
            EdgePolicy = EdgePolicy.StrainAndBlock, ResetOnBreak = true, LinkDensity = 0.25, CloseWhenSolved = true,
            RandomInitialSelection = false, Asymmetric = asymmetric,
        }) with { BreakAnimationMs = 650, IgnoresFirstMoveAfterBreak = true, MoveRightDelta = -1 };

    /// <summary>One attempt at the untouched lock (as after loading a save); optionally interrupted after some key presses.</summary>
    private static async Task<(SessionResult Result, LockSimulator Sim)> Attempt(LockSimulatorConfig cfg, ILockMemory memory, int interruptAfter = int.MaxValue,
        Microsoft.Extensions.Logging.ILogger? log = null)
    {
        var sim = new LockSimulator(cfg);
        sim.BeforePress = (_, s) => { if (s.KeyPresses >= interruptAfter) s.Visible = false; }; // a guard attacks
        var result = await new LockpickSession(sim, sim, Options(memory), log).RunAsync();
        return (result, sim);
    }

    [Fact]
    public async Task InterruptedLock_IsContinued_AfterLoadingASave_AndRestartingTheApp()
    {
        var runs = int.TryParse(Environment.GetEnvironmentVariable("LOCK_RUNS"), out var n) ? n : 30;
        var rng = new Random(11);
        var locks = Enumerable.Range(0, runs).Select(i => (Cfg: RandomLock(rng, 4 + i % 3), Cut: rng.Next(4, 22))).ToList();
        int firstBreaks = 0, freshPresses = 0, freshBreaks = 0, presses = 0, breaks = 0, againPresses = 0, againBreaks = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, runs), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (i, _) =>
        {
            var (cfg, cut) = locks[i];
            var path = Path.Combine(_dir, $"{i}.json");
            var first = await Attempt(cfg, new LockMemoryFile(path), cut);
            var fresh = await Attempt(cfg, new LockMemoryFile(null));
            var second = await Attempt(cfg, new LockMemoryFile(path)); // read back from disk
            Assert.True(second.Sim.IsSolved, $"#{i} {cfg}: {second.Result}\n{second.Result.LearnedLinks}\n{cfg.ToLinkModel()}");
            var third = await Attempt(cfg, new LockMemoryFile(path));
            Assert.True(third.Sim.IsSolved, $"#{i} third attempt {cfg}: {third.Result}");
            Interlocked.Add(ref firstBreaks, first.Sim.Breaks);
            Interlocked.Add(ref freshPresses, fresh.Result.KeyPresses);
            Interlocked.Add(ref freshBreaks, fresh.Sim.Breaks);
            Interlocked.Add(ref presses, second.Result.KeyPresses);
            Interlocked.Add(ref breaks, second.Sim.Breaks);
            Interlocked.Add(ref againPresses, third.Result.KeyPresses);
            Interlocked.Add(ref againBreaks, third.Sim.Breaks);
        });
        output.WriteLine($"{runs} locks: without memory {freshPresses / (double)runs:0.0} presses, {freshBreaks} breaks | after an interruption ({firstBreaks} breaks) " +
                         $"{presses / (double)runs:0.0} presses, {breaks} breaks | known lock {againPresses / (double)runs:0.0} presses, {againBreaks} breaks");
        Assert.True(presses < freshPresses);
        Assert.True(againPresses < presses);
        Assert.True(breaks <= freshBreaks);
    }

    [Fact]
    public async Task KnownLock_IsOpened_WithoutProbing_OrBreaks()
    {
        // The chest that cost 4-5 picks in each of three live attempts on 2026-12-20.
        var left = new int[5, 5];
        left[0, 1] = 1;
        left[1, 0] = 1;
        left[1, 2] = 1;
        left[2, 1] = 1;
        left[3, 0] = 1;
        left[3, 1] = 1;
        left[3, 2] = -1;
        left[4, 0] = -1;
        left[4, 1] = 1;
        left[4, 2] = 1;
        var cfg = new LockSimulatorConfig
        {
            InitialPositions = [5, 5, 6, 1, 5], LeftEffects = left, MoveRightDelta = -1, EdgePolicy = EdgePolicy.StrainAndBlock,
            ResetOnBreak = true, BreakAnimationMs = 650, IgnoresFirstMoveAfterBreak = true, CloseWhenSolved = true,
        };
        Assert.NotNull(Solving.LockSolver.Shared.Solve(new LockState(cfg.InitialPositions), 0, cfg.ToLinkModel()));
        var memory = new LockMemoryFile(FilePath);
        var first = await Attempt(cfg, memory);
        var second = await Attempt(cfg, new LockMemoryFile(FilePath), log: new TestLogger(output));
        Assert.Equal(SessionOutcome.Solved, first.Result.Outcome);
        Assert.Equal(SessionOutcome.Solved, second.Result.Outcome);
        Assert.Equal(0, second.Sim.Breaks);
        Assert.Equal(0, second.Sim.Strains);
        Assert.True(second.Result.KeyPresses < first.Result.KeyPresses);
        Assert.Equal(1, memory.Count);
        output.WriteLine($"{first.Result.KeyPresses} presses, {first.Sim.Breaks} breaks -> {second.Result.KeyPresses} presses, {second.Sim.Breaks} breaks");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherLock_WithTheSameLayout_IsRecognisedAsDifferent(bool asymmetric)
    {
        var rng = new Random(5);
        var tested = 0;
        var count = int.TryParse(Environment.GetEnvironmentVariable("LOCK_RUNS"), out var n) ? n : 12;
        while (tested < count)
        {
            var a = RandomLock(rng, 5, asymmetric);
            var b = RandomLock(rng, 5, asymmetric) with { InitialPositions = a.InitialPositions };
            if (Solving.LockSolver.Shared.Solve(new LockState(b.InitialPositions), 0, b.ToLinkModel()) is null) continue;
            tested++;
            var memory = new LockMemoryFile(null);
            Assert.True((await Attempt(a, memory)).Sim.IsSolved);
            var other = await Attempt(b, memory);
            Assert.True(other.Sim.IsSolved, $"{b}: {other.Result}\n{other.Result.LearnedLinks}\n{b.ToLinkModel()}");
            // Both stay known, whichever comes next.
            Assert.True((await Attempt(a, memory)).Sim.IsSolved);
            Assert.True((await Attempt(b, memory)).Sim.IsSolved);
            Assert.InRange(memory.Count, 1, 3);
        }
    }

    [Fact]
    public async Task LockLeftHalfway_IsRecognised_ByItsLastLayout()
    {
        var cfg = RandomLock(new Random(21), 5);
        var memory = new LockMemoryFile(FilePath);
        var first = await Attempt(cfg, memory, interruptAfter: 16);
        Assert.NotEqual(SessionOutcome.Solved, first.Result.Outcome);
        Assert.NotEqual(new LockState(cfg.InitialPositions), first.Result.FinalState);
        var rest = cfg with { InitialPositions = first.Result.FinalState!.ToArray() };
        Assert.Single(memory.Find(first.Result.FinalState));
        var second = await Attempt(rest, new LockMemoryFile(FilePath));
        Assert.True(second.Sim.IsSolved, second.Result.ToString());
        Assert.Equal(1, new LockMemoryFile(FilePath).Count);
    }

    [Fact]
    public void DamagedFile_IsSetAside()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "[{\"Id\":");
        var memory = new LockMemoryFile(FilePath);
        Assert.Equal(0, memory.Count);
        Assert.True(File.Exists(FilePath + ".corrupt"));
        memory.Save(new LockRecord { Id = "a", Initial = [1, 2, 3, 4], LastUsed = DateTimeOffset.UtcNow });
        Assert.Single(new LockMemoryFile(FilePath).Find(new LockState(1, 2, 3, 4)));
        File.WriteAllText(FilePath, "[{\"Id\":\"x\",\"Initial\":[1,9],\"Moves\":[],\"Blocks\":[]},null]");
        Assert.Equal(0, new LockMemoryFile(FilePath).Count);
    }

    [Fact]
    public void OnlyTheLastFiveLocks_AreRemembered()
    {
        var memory = new LockMemoryFile(FilePath);
        for (var i = 0; i < 30; i++)
            memory.Save(new LockRecord { Id = $"{i}", Initial = [i % 7, i / 7, 0, 0], LastUsed = DateTimeOffset.UnixEpoch.AddDays(i) });
        Assert.Equal(5, memory.Count);
        // Using a lock again makes it the most recent one.
        memory.Save(memory.Find(new LockState(25 % 7, 25 / 7, 0, 0)).Single() with { LastUsed = DateTimeOffset.UnixEpoch.AddDays(50) });
        memory.Save(new LockRecord { Id = "new", Initial = [6, 6, 6, 6], LastUsed = DateTimeOffset.UnixEpoch.AddDays(51) });
        Assert.Single(memory.Find(new LockState(25 % 7, 25 / 7, 0, 0)));
        Assert.Empty(memory.Find(new LockState(26 % 7, 26 / 7, 0, 0)));
        Assert.Equal(5, new LockMemoryFile(FilePath).Count);
        Assert.Empty(memory.Find(new LockState(0, 0, 0, 0)));
        Assert.Single(memory.Find(new LockState(1, 4, 0, 0)));
        for (var i = 0; i < 6; i++)
            memory.Save(new LockRecord { Id = $"same{i}", Initial = [5, 5, 5, 5], LastUsed = DateTimeOffset.UnixEpoch.AddDays(100 + i) });
        Assert.Equal(["same5", "same4", "same3"], memory.Find(new LockState(5, 5, 5, 5)).Select(r => r.Id));
    }
}
