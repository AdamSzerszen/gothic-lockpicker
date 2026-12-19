using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Auto;
using GothicLockpicker.Core.Session;

namespace GothicLockpicker.Core.Tests;

public class AutoModeControllerTests
{
    private sealed class FakeWatcher : IMinigameWatcher
    {
        public event EventHandler<DetectionResult>? MinigameAppeared;
        public event EventHandler? MinigameClosed;
        public bool IsRunning { get; private set; }
        public int StartCalls { get; private set; }
        public void Start() { IsRunning = true; StartCalls++; }
        public void Stop() => IsRunning = false;
        public void Dispose() { }

        public void Appear() => MinigameAppeared?.Invoke(this, new DetectionResult { MinigameVisible = true, Positions = [1, 2, 3, 4] });
        public void Close() => MinigameClosed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class FakeHints(KeyHints hints) : IKeyHintReader
    {
        public KeyHints Hints { get; set; } = hints;
        public bool Throw { get; set; }
        public Task<KeyHints> ReadAsync(CancellationToken ct) =>
            Throw ? Task.FromException<KeyHints>(new InvalidOperationException("OCR failed")) : Task.FromResult(Hints);
    }

    /// <summary>Session runner whose sessions complete when the test says so.</summary>
    private sealed class FakeRunner
    {
        private TaskCompletionSource<SessionResult> _tcs = NewTcs();
        public List<KeyBindingSet> Calls { get; } = new();
        public CancellationToken LastToken { get; private set; }
        public bool AutoComplete { get; set; }

        public Task<SessionResult> Run(KeyBindingSet bindings, CancellationToken ct)
        {
            lock (Calls) Calls.Add(bindings);
            LastToken = ct;
            if (AutoComplete) return Task.FromResult(Result(SessionOutcome.Solved));
            var tcs = _tcs;
            ct.Register(() => tcs.TrySetCanceled(ct));
            return tcs.Task;
        }

        public void Complete(SessionOutcome outcome)
        {
            var tcs = _tcs;
            _tcs = NewTcs();
            tcs.SetResult(Result(outcome));
        }

        private static SessionResult Result(SessionOutcome o) => new(o, o.ToString(), null, 10, TimeSpan.FromSeconds(1));
        private static TaskCompletionSource<SessionResult> NewTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly KeyBindingSet Fallback = KeyBindingSet.Default;

    private static KeyHints FullHints(double confidence = 0.95) => new(new Dictionary<GameKey, KeyBinding>
    {
        [GameKey.SelectUp] = new("Up", 0x48, true),
        [GameKey.SelectDown] = new("Down", 0x50, true),
        [GameKey.MoveLeft] = new("Left", 0x4B, true),
        [GameKey.MoveRight] = new("Right", 0x4D, true),
    }, confidence, "up down left right");

    private static (AutoModeController C, FakeWatcher W, FakeHints H, FakeRunner R) Create(KeyHints? hints = null)
    {
        var w = new FakeWatcher();
        var h = new FakeHints(hints ?? FullHints());
        var r = new FakeRunner();
        var c = new AutoModeController(w, h, () => Fallback, r.Run);
        return (c, w, h, r);
    }

    private static async Task SettleAsync(AutoModeController c)
    {
        var t = c.SessionTask;
        if (t is not null) await t.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public void StartsPaused_StartArms_StopPauses()
    {
        var (c, w, _, _) = Create();
        var states = new List<AutoModeState>();
        c.StateChanged += (_, s) => states.Add(s);
        Assert.Equal(AutoModeState.Paused, c.State);
        c.Start();
        Assert.Equal(AutoModeState.Armed, c.State);
        Assert.True(w.IsRunning);
        c.Start(); // no-op
        c.Stop();
        Assert.Equal(AutoModeState.Paused, c.State);
        Assert.False(w.IsRunning);
        Assert.Equal([AutoModeState.Armed, AutoModeState.Paused], states);
    }

    [Fact]
    public void AppearedWhilePaused_IsIgnored()
    {
        var (c, w, _, r) = Create();
        w.Appear();
        Assert.Empty(r.Calls);
        Assert.Equal(AutoModeState.Paused, c.State);
    }

    [Fact]
    public async Task Appeared_RunsSession_WithHintBindings_ThenWaitsForClose()
    {
        var (c, w, _, r) = Create();
        KeysResolvedEventArgs? keys = null;
        SessionResult? completed = null;
        c.KeysResolved += (_, e) => keys = e;
        c.SessionCompleted += (_, e) => completed = e;
        c.Start();
        w.Appear();
        Assert.Equal(AutoModeState.Running, c.State);
        await WaitForAsync(() => r.Calls.Count == 1);
        Assert.Equal("Up", r.Calls[0].SelectUp.DisplayName);
        Assert.Equal("Right", r.Calls[0].MoveRight.DisplayName);
        Assert.Equal("R", r.Calls[0].ResetLock.DisplayName); // fallback for the missing key
        Assert.NotNull(keys);

        r.Complete(SessionOutcome.Failed);
        await SettleAsync(c);
        Assert.Equal(SessionOutcome.Failed, completed!.Outcome);
        Assert.Equal(AutoModeState.WaitingForClose, c.State);

        // Same lock still open: no retry.
        w.Appear();
        Assert.Single(r.Calls);
        Assert.Equal(AutoModeState.WaitingForClose, c.State);

        w.Close();
        Assert.Equal(AutoModeState.Armed, c.State);
        w.Appear();
        await WaitForAsync(() => r.Calls.Count == 2);
        r.Complete(SessionOutcome.Solved);
        await SettleAsync(c);
    }

    [Fact]
    public async Task ClosedDuringSession_RearmsImmediately()
    {
        var (c, w, _, r) = Create();
        c.Start();
        w.Appear();
        await WaitForAsync(() => r.Calls.Count == 1);
        w.Close(); // lock opened -> minigame closed while the session is finishing
        Assert.Equal(AutoModeState.Running, c.State);
        r.Complete(SessionOutcome.Solved);
        await SettleAsync(c);
        Assert.Equal(AutoModeState.Armed, c.State);
    }

    [Fact]
    public async Task AppearedWhileRunning_IsIgnored()
    {
        var (c, w, _, r) = Create();
        c.Start();
        w.Appear();
        await WaitForAsync(() => r.Calls.Count == 1);
        w.Appear();
        w.Appear();
        await Task.Delay(50);
        Assert.Single(r.Calls);
        r.Complete(SessionOutcome.Solved);
        await SettleAsync(c);
    }

    [Fact]
    public async Task Abort_CancelsSession_AndPauses()
    {
        var (c, w, _, r) = Create();
        SessionResult? completed = null;
        c.SessionCompleted += (_, e) => completed = e;
        c.Start();
        w.Appear();
        await WaitForAsync(() => r.Calls.Count == 1);
        c.Abort();
        Assert.Equal(AutoModeState.Paused, c.State);
        Assert.False(w.IsRunning);
        await SettleAsync(c);
        Assert.True(r.LastToken.IsCancellationRequested);
        Assert.Equal(SessionOutcome.Aborted, completed!.Outcome);
        Assert.Equal(AutoModeState.Paused, c.State); // stays paused after the session ended

        // Closing/appearing while paused does nothing.
        w.Close();
        w.Appear();
        Assert.Single(r.Calls);
        c.Start();
        Assert.Equal(AutoModeState.Armed, c.State);
    }

    [Fact]
    public async Task IncompleteHints_MergeOntoFallback()
    {
        var partial = new KeyHints(new Dictionary<GameKey, KeyBinding> { [GameKey.MoveLeft] = new("J", 0x24) }, 0.9, "J");
        var (c, w, _, r) = Create(partial);
        KeysResolvedEventArgs? keys = null;
        c.KeysResolved += (_, e) => keys = e;
        c.Start();
        w.Appear();
        await WaitForAsync(() => r.Calls.Count == 1);
        Assert.Equal("J", r.Calls[0].MoveLeft.DisplayName);
        Assert.Equal("W", r.Calls[0].SelectUp.DisplayName);
        Assert.Equal("D", r.Calls[0].MoveRight.DisplayName);
        Assert.True(keys!.UsedFallback);
        r.Complete(SessionOutcome.Solved);
        await SettleAsync(c);
    }

    [Theory]
    [InlineData(true)]  // A/D read for both actions
    [InlineData(false)] // A/D read only for the selection: collides with the configured move keys
    public async Task ContradictoryHints_UseFallback(bool complete)
    {
        KeyBinding a = new("A", 0x1E), d = new("D", 0x20);
        var read = new Dictionary<GameKey, KeyBinding> { [GameKey.SelectUp] = a, [GameKey.SelectDown] = d };
        if (complete) (read[GameKey.MoveLeft], read[GameKey.MoveRight]) = (a, d);
        var hints = new KeyHints(read, 0.9, "?? Select A/D Move");
        Assert.False(hints.IsComplete);
        var (c, w, _, r) = Create(hints);
        KeysResolvedEventArgs? keys = null;
        c.KeysResolved += (_, e) => keys = e;
        c.Start();
        w.Appear();
        await WaitForAsync(() => r.Calls.Count == 1);
        Assert.Equal(Fallback, r.Calls[0]);
        Assert.True(keys!.UsedFallback);
        r.Complete(SessionOutcome.Solved);
        await SettleAsync(c);
    }

    [Fact]
    public async Task HintReaderFailure_UsesFallback()
    {
        var (c, w, h, r) = Create();
        h.Throw = true;
        c.Start();
        w.Appear();
        await WaitForAsync(() => r.Calls.Count == 1);
        Assert.Equal(Fallback, r.Calls[0]);
        r.Complete(SessionOutcome.Solved);
        await SettleAsync(c);
    }

    [Fact]
    public async Task LowConfidenceHints_CanBeIgnored()
    {
        var w = new FakeWatcher();
        var r = new FakeRunner { AutoComplete = true };
        var c = new AutoModeController(w, new FakeHints(FullHints(0.2)), () => Fallback, r.Run) { IgnoreLowConfidenceHints = true };
        c.Start();
        w.Appear();
        await SettleAsync(c);
        Assert.Equal(Fallback, r.Calls[0]);

        var w2 = new FakeWatcher();
        var r2 = new FakeRunner { AutoComplete = true };
        var c2 = new AutoModeController(w2, new FakeHints(FullHints(0.2)), () => Fallback, r2.Run);
        c2.Start();
        w2.Appear();
        await SettleAsync(c2);
        Assert.Equal("Up", r2.Calls[0].SelectUp.DisplayName); // default: merged with a warning
    }

    [Fact]
    public async Task RunnerException_BecomesFailedResult_AndWaitsForClose()
    {
        var w = new FakeWatcher();
        SessionResult? completed = null;
        var c = new AutoModeController(w, new FakeHints(FullHints()), () => Fallback, (_, _) => throw new InvalidOperationException("boom"));
        c.SessionCompleted += (_, e) => completed = e;
        c.Start();
        w.Appear();
        await SettleAsync(c);
        Assert.Equal(SessionOutcome.Failed, completed!.Outcome);
        Assert.Equal(AutoModeState.WaitingForClose, c.State);
    }

    [Fact]
    public async Task ConcurrentEvents_AreHandledSafely()
    {
        var w = new FakeWatcher();
        var r = new FakeRunner { AutoComplete = true };
        var c = new AutoModeController(w, new FakeHints(FullHints()), () => Fallback, r.Run);
        c.Start();
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (var k = 0; k < 200; k++)
            {
                if ((k + i) % 2 == 0) w.Appear(); else w.Close();
            }
        })).ToArray();
        await Task.WhenAll(tasks);
        await SettleAsync(c);
        w.Close();
        await WaitForAsync(() => c.State == AutoModeState.Armed);
        c.Dispose();
        Assert.Equal(AutoModeState.Paused, c.State);
    }
}
