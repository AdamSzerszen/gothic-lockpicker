using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Profile;
using GothicLockpicker.Vision.Synthetic;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Tests;

public class ContentRectDetectorTests
{
    private static readonly ContentRectSettings Settings = new();

    /// <summary>Places <paramref name="content"/> (resized to fit, centred) on a black canvas like a windowed stream.</summary>
    internal static Mat Embed(Mat content, int canvasW, int canvasH, out Rect placed)
    {
        var s = Math.Min(canvasW / (double)content.Width, canvasH / (double)content.Height);
        var w = (int)Math.Round(content.Width * s);
        var h = (int)Math.Round(content.Height * s);
        placed = new Rect((canvasW - w) / 2, (canvasH - h) / 2, w, h);
        var canvas = new Mat(canvasH, canvasW, MatType.CV_8UC3, Scalar.All(0));
        using var resized = new Mat();
        Cv2.Resize(content, resized, new Size(w, h), 0, 0, s < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic);
        using (var roi = new Mat(canvas, placed))
            resized.CopyTo(roi);
        return canvas;
    }

    private static Mat Scene(int w = 1920, int h = 1080) =>
        SyntheticLockRenderer.Render(new SyntheticLockOptions { Width = w, Height = h, Positions = [1, 2, 3, 4], Selected = 0 });

    private static void AssertNear(Rect expected, Rect actual, int tol = 3)
    {
        Assert.InRange(actual.X, expected.X - tol, expected.X + tol);
        Assert.InRange(actual.Y, expected.Y - tol, expected.Y + tol);
        Assert.InRange(actual.Width, expected.Width - 2 * tol, expected.Width + 2 * tol);
        Assert.InRange(actual.Height, expected.Height - 2 * tol, expected.Height + 2 * tol);
    }

    [Theory]
    [InlineData(1920, 991)]   // GeForce NOW windowed: pillarbox
    [InlineData(1920, 1200)]  // 16:10 window: letterbox
    [InlineData(2560, 1080)]  // 21:9 window: pillarbox
    [InlineData(1280, 1024)]  // 5:4: letterbox
    public void Finds_Content_Inside_Black_Bars(int w, int h)
    {
        using var scene = Scene();
        using var canvas = Embed(scene, w, h, out var placed);
        var r = ContentRectDetector.Detect(canvas, Settings, out var reliable);
        Assert.True(reliable);
        AssertNear(placed, r);
    }

    [Fact]
    public void Full_Frame_Without_Bars()
    {
        using var scene = Scene();
        Assert.Equal(new Rect(0, 0, 1920, 1080), ContentRectDetector.Detect(scene, Settings, out var reliable));
        Assert.True(reliable);
        using var wide = Scene(3440, 1440);
        Assert.Equal(new Rect(0, 0, 3440, 1440), ContentRectDetector.Detect(wide, Settings, out _));
    }

    [Fact]
    public void Dark_Edges_Of_The_Content_Snap_To_16x9()
    {
        using var scene = Scene();
        // A dark scene: the outer 40 px of the content are (almost) black.
        Cv2.Rectangle(scene, new Rect(0, 0, 40, 1080), Scalar.All(5), -1);
        Cv2.Rectangle(scene, new Rect(1880, 0, 40, 1080), Scalar.All(5), -1);
        using var canvas = Embed(scene, 1920, 991, out var placed);
        var r = ContentRectDetector.Detect(canvas, Settings, out _);
        AssertNear(placed, r, 2);
    }

    [Fact]
    public void Black_Frame_Is_Unreliable_And_Keeps_Cache()
    {
        using var scene = Scene();
        using var canvas = Embed(scene, 1920, 991, out var placed);
        using var black = new Mat(991, 1920, MatType.CV_8UC3, Scalar.All(0));
        Assert.Equal(new Rect(0, 0, 1920, 991), ContentRectDetector.Detect(black, Settings, out var reliable));
        Assert.False(reliable);

        var detector = new ContentRectDetector(Settings);
        AssertNear(placed, detector.Get(canvas));
        AssertNear(placed, detector.Get(black)); // a black (loading) frame keeps the last known rectangle
    }

    [Fact]
    public void Cache_Follows_Frame_Size_Changes()
    {
        var detector = new ContentRectDetector(Settings);
        using var scene = Scene();
        using var a = Embed(scene, 1920, 991, out var pa);
        using var b = Embed(scene, 1600, 1000, out var pb);
        AssertNear(pa, detector.Get(a));
        AssertNear(pb, detector.Get(b));
        AssertNear(pa, detector.Get(a));
    }

    [Fact]
    public void Disabled_Returns_Full_Frame()
    {
        using var scene = Scene();
        using var canvas = Embed(scene, 1920, 991, out _);
        var detector = new ContentRectDetector(Settings with { Enabled = false });
        Assert.Equal(new Rect(0, 0, 1920, 991), detector.Get(canvas));
    }
}
