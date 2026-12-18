using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Detection;
using GothicLockpicker.Vision.Synthetic;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Tests;

public class RowLockDetectorTests
{
    private static readonly RowLockDetector Detector = new(Synth.Profile);

    public static TheoryData<int, int, int[], int> Cases()
    {
        var data = new TheoryData<int, int, int[], int>();
        (int W, int H)[] resolutions = [(1280, 720), (1920, 1080), (2560, 1440), (3840, 2160), (3440, 1440), (1440, 1080), (1600, 900)];
        int[][] layouts =
        [
            [0, 5, 2, 6, 1],
            [3, 3, 0, 6],
            [6, 0, 6, 0, 6, 0, 6],
            [1, 2, 4, 5, 3, 0, 6, 2],
            [0, 0, 0, 0, 0, 0],
            [6, 6, 6, 6],
            [3, 3, 3, 3, 3, 2],
        ];
        var i = 0;
        foreach (var (w, h) in resolutions)
        {
            foreach (var layout in layouts)
            {
                // Selection cycles through -1 (none) and every plate index.
                data.Add(w, h, layout, i % (layout.Length + 1) - 1);
                i++;
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Detects_Synthetic_Lock(int width, int height, int[] positions, int selected)
    {
        using var frame = Synth.Render(width, height, positions, selected, seed: width + positions.Length);
        var r = Detector.Detect(frame);
        Assert.True(r.MinigameVisible, r.Diagnostics);
        Assert.Equal(positions, r.Positions);
        Assert.Equal(selected, r.SelectedPlate);
        Assert.False(r.Solved);
        Assert.Equal(width, r.FrameWidth);
        Assert.Equal(height, r.FrameHeight);
        Assert.InRange(r.Confidence, 0.5, 1.0);
        Assert.NotNull(r.PanelBounds);
        Assert.Equal(positions.Length, r.Plates!.Count);
        Assert.All(r.Plates, p => Assert.Equal(LockConstants.HoleCount, p.Holes.Count));
        Assert.True(Detector.IsPanelVisible(frame));
    }

    [Theory]
    [InlineData(1920, 1080, 4)]
    [InlineData(2560, 1440, 6)]
    [InlineData(1280, 720, 7)]
    public void Detects_Solved_Lock(int w, int h, int plates)
    {
        using var frame = Synth.Render(w, h, Enumerable.Repeat(LockConstants.Center, plates).ToArray(), selected: 1);
        var r = Detector.Detect(frame);
        Assert.True(r.MinigameVisible, r.Diagnostics);
        Assert.True(r.Solved);
        Assert.All(r.Positions, p => Assert.Equal(LockConstants.Center, p));
    }

    [Fact]
    public void Centered_But_Not_Red_Is_Not_Solved_When_Red_Required()
    {
        using var frame = SyntheticLockRenderer.Render(new SyntheticLockOptions { Positions = [3, 3, 3, 3], Selected = 0, RedWhenCentered = false });
        var r = Detector.Detect(frame);
        Assert.True(r.MinigameVisible, r.Diagnostics);
        Assert.Equal([3, 3, 3, 3], r.Positions);
        Assert.False(r.Solved);

        var lenient = new RowLockDetector(Synth.Profile with { Solved = Synth.Profile.Solved with { RequireAllRed = false } });
        Assert.True(lenient.Detect(frame).Solved);
    }

    [Fact]
    public void No_Selection_Gives_Minus_One()
    {
        using var frame = Synth.Render(1920, 1080, [1, 2, 3, 4, 5], selected: -1);
        var r = Detector.Detect(frame);
        Assert.True(r.MinigameVisible, r.Diagnostics);
        Assert.Equal(-1, r.SelectedPlate);
    }

    [Theory]
    [InlineData(0.85)]
    [InlineData(1.18)]
    public void Custom_Ui_Scale_Is_Found_By_Scale_Search(double uiScale)
    {
        using var frame = Synth.Render(1920, 1080, [2, 4, 6, 0, 1], selected: 3, scale: uiScale);
        var r = Detector.Detect(frame);
        Assert.True(r.MinigameVisible, r.Diagnostics);
        Assert.Equal([2, 4, 6, 0, 1], r.Positions);
        Assert.Equal(3, r.SelectedPlate);
    }

    [Fact]
    public void Shifted_Panel_Is_Found_By_Full_Frame_Fallback()
    {
        using var frame = SyntheticLockRenderer.Render(new SyntheticLockOptions { Positions = [5, 1, 0, 6], Selected = 2, OffsetX = -650, OffsetY = 0 });
        var r = Detector.Detect(frame);
        Assert.True(r.MinigameVisible, r.Diagnostics);
        Assert.Equal([5, 1, 0, 6], r.Positions);
        Assert.StartsWith("[full", r.Diagnostics);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(3440, 1440)]
    [InlineData(1280, 720)]
    public void Background_Only_Is_Not_Visible(int w, int h)
    {
        using var frame = Synth.Background(w, h);
        var r = Detector.Detect(frame);
        Assert.False(r.MinigameVisible);
        Assert.Empty(r.Positions);
        Assert.Equal(-1, r.SelectedPlate);
        Assert.False(Detector.IsPanelVisible(frame));
    }

    public static TheoryData<string> GarbageNames() => ["null", "empty", "tiny", "gray", "bgra", "float", "noise", "black", "white", "huge-aspect"];

    [Theory]
    [MemberData(nameof(GarbageNames))]
    public void Garbage_Frames_Never_Throw(string kind)
    {
        using var mat = kind switch
        {
            "null" => null,
            "empty" => new Mat(),
            "tiny" => new Mat(10, 10, MatType.CV_8UC3, Scalar.All(0)),
            "gray" => new Mat(720, 1280, MatType.CV_8UC1, Scalar.All(40)),
            "bgra" => new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(40)),
            "float" => new Mat(720, 1280, MatType.CV_32FC3, Scalar.All(0.5)),
            "noise" => Noise(),
            "black" => new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0)),
            "white" => new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(255)),
            "huge-aspect" => new Mat(100, 4000, MatType.CV_8UC3, Scalar.All(20)),
            _ => throw new ArgumentException(kind),
        };
        var r = Detector.Detect(mat);
        Assert.False(r.MinigameVisible);
        Assert.False(Detector.IsPanelVisible(mat));
        var real = LockDetectorFactory.Create(new Profile.VisionProfile());
        Assert.False(real.Detect(mat).MinigameVisible);
        Assert.False(real.IsPanelVisible(mat));

        static Mat Noise()
        {
            var m = new Mat(1080, 1920, MatType.CV_8UC3);
            Cv2.Randu(m, Scalar.All(0), Scalar.All(255));
            return m;
        }
    }

    [Fact]
    public void Gray_And_Bgra_Inputs_Are_Accepted()
    {
        using var frame = Synth.Render(1920, 1080, [0, 1, 2, 3, 4], 0);
        using var bgra = new Mat();
        Cv2.CvtColor(frame, bgra, ColorConversionCodes.BGR2BGRA);
        var r = Detector.Detect(bgra);
        Assert.True(r.MinigameVisible, r.Diagnostics);
        Assert.Equal([0, 1, 2, 3, 4], r.Positions);
    }

    [Fact]
    public void Real_Game_Profile_Does_Not_See_Synthetic_Frames()
    {
        using var frame = Synth.Render(1920, 1080, [0, 1, 2, 3, 4], 0);
        var real = LockDetectorFactory.Create(new Profile.VisionProfile());
        Assert.False(real.IsPanelVisible(frame));
    }

    [Fact]
    public void Visibility_Check_Is_Cheap()
    {
        using var frame = Synth.Render(3840, 2160, [0, 1, 2, 3, 4], 0);
        Detector.IsPanelVisible(frame); // warm-up
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5; i++)
            Assert.True(Detector.IsPanelVisible(frame));
        Assert.True(sw.ElapsedMilliseconds / 5 < 150, $"IsPanelVisible took {sw.ElapsedMilliseconds / 5} ms");
    }
}
