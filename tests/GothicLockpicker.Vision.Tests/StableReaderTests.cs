using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Detection;

namespace GothicLockpicker.Vision.Tests;

public class StableReaderTests
{
    private static readonly RowLockDetector Detector = new(Synth.Profile);

    // Generous timeout: these tests check WHICH reading is accepted, and a busy CI machine can stall for seconds.
    private static AppSettings Settings(int timeoutMs = 60_000, int intervalMs = 1) =>
        new() { StableReadTimeoutMs = timeoutMs, StableReadIntervalMs = intervalMs };

    [Fact]
    public async Task Returns_After_Two_Equal_Readings()
    {
        using var a = Synth.Render(1280, 720, [0, 1, 2, 3], 0);
        using var b = Synth.Render(1280, 720, [0, 1, 2, 4], 0, seed: 7);
        using var source = new InMemoryFrameSource();
        source.Enqueue(a); // animation frame
        source.Enqueue(b);
        source.Enqueue(b);
        using var reader = new StableReader(source, Detector, Settings());
        var r = await reader.ReadStableAsync(CancellationToken.None);
        Assert.Equal([0, 1, 2, 4], r.Positions);
        Assert.Equal(3, source.CaptureCount);
        Assert.Same(r, reader.LastResult);
        using var last = reader.GetLastFrameCopy();
        Assert.NotNull(last);
    }

    [Fact]
    public async Task Times_Out_When_State_Keeps_Changing()
    {
        using var source = new InMemoryFrameSource();
        for (var i = 0; i < 40; i++)
        {
            using var f = Synth.Render(1280, 720, [i % 7, 0, 0, 0], 0, seed: i);
            source.Enqueue(f);
        }

        using var reader = new StableReader(source, Detector, Settings(timeoutMs: 150, intervalMs: 5));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await reader.ReadStableAsync(CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds >= 150);
        Assert.True(r.MinigameVisible);
        Assert.True(source.CaptureCount < 40);
    }

    [Fact]
    public async Task No_Frame_Is_Not_Visible()
    {
        using var source = new InMemoryFrameSource();
        using var reader = new StableReader(source, Detector, Settings());
        var r = await reader.ReadStableAsync(CancellationToken.None);
        Assert.False(r.MinigameVisible);
        Assert.Contains("no frame", r.Diagnostics);
    }

    [Fact]
    public async Task Raises_FrameAnalyzed_And_Survives_Throwing_Handler()
    {
        using var frame = Synth.Render(1280, 720, [5, 4, 3], 2);
        using var source = new InMemoryFrameSource(frame);
        using var reader = new StableReader(source, Detector, Settings());
        var count = 0;
        reader.FrameAnalyzed += (_, e) =>
        {
            Assert.Equal(1280, e.Frame.Width);
            Interlocked.Increment(ref count);
        };
        reader.FrameAnalyzed += (_, _) => throw new InvalidOperationException("boom");
        var r = await reader.ReadOnceAsync(CancellationToken.None);
        Assert.Equal([5, 4, 3], r.Positions);
        Assert.Equal(2, r.SelectedPlate);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Transient_Readings_Are_Not_Accepted_As_Stable()
    {
        using var frame = Synth.Render(640, 360, [1, 2, 3], 0);
        using var source = new InMemoryFrameSource(frame);
        var fake = new ScriptedDetector(
            DetectionResult.NotVisible("animation"),
            DetectionResult.NotVisible("animation"),
            DetectionResult.NotVisible("animation"),
            new DetectionResult { MinigameVisible = true, Positions = [1, 2, 3], SelectedPlate = 0 },
            new DetectionResult { MinigameVisible = true, Positions = [1, 2, 3], SelectedPlate = 0 });
        using var reader = new StableReader(source, fake, Settings());
        var r = await reader.ReadStableAsync(CancellationToken.None);
        Assert.True(r.MinigameVisible);
        Assert.Equal(5, fake.Calls);
    }

    [Fact]
    public async Task Really_Hidden_Screen_Is_Stable_Immediately()
    {
        using var frame = Synth.Render(640, 360, [1, 2, 3], 0);
        using var source = new InMemoryFrameSource(frame);
        var fake = new ScriptedDetector(DetectionResult.NotVisible("gone")) { PanelVisible = false };
        using var reader = new StableReader(source, fake, Settings());
        var r = await reader.ReadStableAsync(CancellationToken.None);
        Assert.False(r.MinigameVisible);
        Assert.Equal(2, fake.Calls);
    }

    /// <summary>Returns the scripted results in order (the last one repeats); IsPanelVisible is constant.</summary>
    private sealed class ScriptedDetector(params DetectionResult[] results) : ILockDetector
    {
        private int _calls;
        public int Calls => _calls;
        public bool PanelVisible { get; init; } = true;
        public Profile.VisionProfile Profile { get; } = new();

        public DetectionResult Detect(OpenCvSharp.Mat? frame)
        {
            var i = Interlocked.Increment(ref _calls) - 1;
            return results[Math.Min(i, results.Length - 1)];
        }

        public bool IsPanelVisible(OpenCvSharp.Mat? frame) => PanelVisible;
    }

    [Fact]
    public async Task Honors_Cancellation()
    {
        using var source = new InMemoryFrameSource();
        using var reader = new StableReader(source, Detector, Settings());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadStableAsync(cts.Token));
    }
}
