using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Detection;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Tests;

public sealed class MinigameWatcherTests : IDisposable
{
    private static readonly RowLockDetector Detector = new(Synth.Profile);
    private readonly Mat _visible = Synth.Render(1280, 720, [1, 2, 3, 4, 5], 1);
    private readonly Mat _hidden = Synth.Background(1280, 720);

    public void Dispose()
    {
        _visible.Dispose();
        _hidden.Dispose();
    }

    private static AppSettings Settings(int stable = 3, int pollMs = 250) => new() { AutoStableFrames = stable, AutoPollIntervalMs = pollMs };

    [Fact]
    public void Appears_After_Stable_Frames_And_Closes_After_Invisible_Frames()
    {
        using var source = new InMemoryFrameSource();
        using var watcher = new MinigameWatcher(source, Detector, Settings(stable: 3)) { CloseAfterInvisibleFrames = 2 };
        var appeared = new List<DetectionResult>();
        var closed = 0;
        watcher.MinigameAppeared += (_, r) => appeared.Add(r);
        watcher.MinigameClosed += (_, _) => closed++;

        source.SetFrame(_hidden);
        watcher.Tick();
        source.SetFrame(_visible);
        watcher.Tick();
        watcher.Tick();
        Assert.Empty(appeared);
        watcher.Tick();
        Assert.Single(appeared);
        Assert.Equal([1, 2, 3, 4, 5], appeared[0].Positions);
        Assert.True(watcher.IsMinigameShown);

        // Still visible: no repeated event.
        watcher.Tick();
        watcher.Tick();
        Assert.Single(appeared);

        // One invisible frame (flicker) does not close.
        source.SetFrame(_hidden);
        watcher.Tick();
        source.SetFrame(_visible);
        watcher.Tick();
        Assert.Equal(0, closed);

        source.SetFrame(_hidden);
        watcher.Tick();
        watcher.Tick();
        Assert.Equal(1, closed);
        Assert.False(watcher.IsMinigameShown);

        // Re-appears after another stable run.
        source.SetFrame(_visible);
        for (var i = 0; i < 3; i++)
            watcher.Tick();
        Assert.Equal(2, appeared.Count);
    }

    [Fact]
    public void Interrupted_Visible_Run_Restarts_Counting()
    {
        using var source = new InMemoryFrameSource();
        using var watcher = new MinigameWatcher(source, Detector, Settings(stable: 3));
        var appeared = 0;
        watcher.MinigameAppeared += (_, _) => appeared++;
        source.SetFrame(_visible);
        watcher.Tick();
        watcher.Tick();
        source.SetFrame(null); // window minimized / no frame
        watcher.Tick();
        source.SetFrame(_visible);
        watcher.Tick();
        watcher.Tick();
        Assert.Equal(0, appeared);
        watcher.Tick();
        Assert.Equal(1, appeared);
    }

    [Fact]
    public void Reset_Allows_Reappearing_While_Visible()
    {
        using var source = new InMemoryFrameSource(_visible);
        using var watcher = new MinigameWatcher(source, Detector, Settings(stable: 1));
        var appeared = 0;
        watcher.MinigameAppeared += (_, _) => appeared++;
        watcher.Tick();
        watcher.Tick();
        Assert.Equal(1, appeared);
        watcher.Reset();
        watcher.Tick();
        Assert.Equal(2, appeared);
    }

    [Fact]
    public async Task Background_Loop_Raises_Events_And_Stops_Cleanly()
    {
        using var source = new InMemoryFrameSource(_hidden);
        var watcher = new MinigameWatcher(source, Detector, Settings(stable: 2, pollMs: 10)) { CloseAfterInvisibleFrames = 2 };
        var appeared = new TaskCompletionSource<DetectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.MinigameAppeared += (_, r) => appeared.TrySetResult(r);
        watcher.MinigameAppeared += (_, _) => throw new InvalidOperationException("handler bug must not kill the loop");
        watcher.MinigameClosed += (_, _) => closed.TrySetResult();

        watcher.Start();
        watcher.Start(); // idempotent
        Assert.True(watcher.IsRunning);
        await Task.Delay(50);
        source.SetFrame(_visible);
        var r = await appeared.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([1, 2, 3, 4, 5], r.Positions);
        source.SetFrame(_hidden);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        watcher.Stop();
        Assert.False(watcher.IsRunning);
        watcher.Stop(); // idempotent
        watcher.Dispose();
        watcher.Dispose();
        Assert.Throws<ObjectDisposedException>(watcher.Start);
    }

    [Fact]
    public async Task Stop_From_Event_Handler_Does_Not_Deadlock()
    {
        using var source = new InMemoryFrameSource(_visible);
        using var watcher = new MinigameWatcher(source, Detector, Settings(stable: 1, pollMs: 10));
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.MinigameAppeared += (_, _) =>
        {
            watcher.Stop();
            stopped.TrySetResult();
        };
        watcher.Start();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(watcher.IsRunning);
    }

    [Fact]
    public void Throwing_Frame_Source_Is_Treated_As_No_Frame()
    {
        using var watcher = new MinigameWatcher(new ThrowingSource(), Detector, Settings(stable: 1));
        watcher.Tick();
        Assert.False(watcher.IsMinigameShown);
    }

    private sealed class ThrowingSource : IFrameSource
    {
        public string Name => "throwing";
        public CapturedFrame? TryCapture() => throw new InvalidOperationException("capture failed");
        public void Dispose() { }
    }
}
