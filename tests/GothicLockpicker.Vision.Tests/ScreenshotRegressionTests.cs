using System.Text.Json;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Detection;
using GothicLockpicker.Vision.Ocr;
using GothicLockpicker.Vision.Profile;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Tests;

/// <summary>Sidecar label of a screenshot (testdata/screenshots/x.png + x.json). Missing fields are not checked.</summary>
public sealed record ScreenshotLabel
{
    /// <summary>Pin positions bottom/front (index 0) → top/back.</summary>
    public int[]? Plates { get; init; }
    public int? PlateCount { get; init; }
    public int? Selected { get; init; }
    public bool? Solved { get; init; }
    /// <summary>Remaining lockpicks shown on the badge.</summary>
    public int? Lockpicks { get; init; }
    public bool Visible { get; init; } = true;
    /// <summary>Optional profile file (relative to the screenshot) instead of the default vision-profile.json.</summary>
    public string? Profile { get; init; }
}

/// <summary>
/// Data-driven regression over real screenshots (testdata/screenshots/*.png with *.json labels, see testdata/README.md).
/// Every labelled screenshot is also checked rescaled to 720p / 1440p / 2160p. Auto-skips (passes) when nothing is labelled.
/// </summary>
public class ScreenshotRegressionTests
{
    private const string None = "(none)";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static IEnumerable<string> Screenshots(bool labelledOnly)
    {
        var dir = TestPaths.ScreenshotsDir;
        if (dir is null || !Directory.Exists(dir))
            return [];
        return Directory.EnumerateFiles(dir)
            .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
            .Where(f => !labelledOnly || File.Exists(Path.ChangeExtension(f, ".json")))
            .Select(Path.GetFileName)
            .OrderBy(f => f)!;
    }

    public static TheoryData<string, int> LabelledCases()
    {
        var data = new TheoryData<string, int>();
        foreach (var f in Screenshots(labelledOnly: true))
        {
            foreach (var h in new[] { 0, 720, 1440, 2160 })
                data.Add(f, h);
        }

        if (data.Count == 0)
            data.Add(None, 0);
        return data;
    }

    /// <summary>Real screenshots showing the lock screen: labelled "visible": true, or unlabelled named "*lock*".</summary>
    public static TheoryData<string, int> LockScreenCases()
    {
        var data = new TheoryData<string, int>();
        foreach (var f in Screenshots(labelledOnly: false).Where(ShowsLockScreen))
        {
            foreach (var h in new[] { 0, 720, 1440, 2160 })
                data.Add(f, h);
        }

        if (data.Count == 0)
            data.Add(None, 0);
        return data;
    }

    private static bool ShowsLockScreen(string file)
    {
        var json = Path.Combine(TestPaths.ScreenshotsDir!, Path.ChangeExtension(file, ".json"));
        if (!File.Exists(json))
            return file.Contains("lock", StringComparison.OrdinalIgnoreCase);
        return JsonSerializer.Deserialize<ScreenshotLabel>(File.ReadAllText(json), JsonOptions)!.Visible;
    }

    private static Mat Load(string file, int height)
    {
        using var source = new FileFrameSource(Path.Combine(TestPaths.ScreenshotsDir!, file)); // strips white padding
        using var frame = source.TryCapture() ?? throw new InvalidDataException(file);
        if (height <= 0 || height == frame.Height)
            return frame.Image.Clone();
        var s = height / (double)frame.Height;
        var scaled = new Mat();
        Cv2.Resize(frame.Image, scaled, new Size((int)Math.Round(frame.Width * s), height), 0, 0, s < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic);
        return scaled;
    }

    [Theory]
    [MemberData(nameof(LabelledCases))]
    public void Labelled_Screenshot_Matches(string file, int height)
    {
        if (file == None)
            return;
        var labelPath = Path.Combine(TestPaths.ScreenshotsDir!, Path.ChangeExtension(file, ".json"));
        var label = JsonSerializer.Deserialize<ScreenshotLabel>(File.ReadAllText(labelPath), JsonOptions)!;
        var profile = label.Profile is null
            ? VisionProfile.Load()
            : VisionProfile.LoadFile(Path.Combine(TestPaths.ScreenshotsDir!, label.Profile));
        var detector = LockDetectorFactory.Create(profile);

        using var img = Load(file, height);
        Assert.Equal(label.Visible, detector.IsPanelVisible(img));

        var r = detector.Detect(img);
        Assert.Equal(label.Visible, r.MinigameVisible);
        if (label.Plates is null && label.PlateCount is null && label.Selected is null && label.Solved is null)
            return; // visibility-only label
        if (!label.Visible)
            return;
        if (label.Plates is not null)
            Assert.Equal(label.Plates, r.Positions);
        if (label.PlateCount is not null)
            Assert.Equal(label.PlateCount, r.PlateCount);
        if (label.Selected is not null)
            Assert.Equal(label.Selected, r.SelectedPlate);
        if (label.Solved is not null)
            Assert.Equal(label.Solved, r.Solved);
        if (label.Lockpicks is not null)
            Assert.Equal(label.Lockpicks, r.LockpicksRemaining);
    }

    /// <summary>The same locks in front of a scene whose right edge (or both edges) is almost black.</summary>
    [Theory]
    [MemberData(nameof(LabelledCases))]
    public void Dark_Scene_Edges_Do_Not_Hide_The_Lock(string file, int height)
    {
        if (file == None || height != 0)
            return;
        var label = JsonSerializer.Deserialize<ScreenshotLabel>(File.ReadAllText(Path.Combine(TestPaths.ScreenshotsDir!, Path.ChangeExtension(file, ".json"))), JsonOptions)!;
        if (!label.Visible || label.Plates is null)
            return;
        foreach (var left in new[] { 0, 140 })
        {
            using var img = Load(file, 0);
            var edge = (int)(0.925 * img.Width); // right of every lock
            Cv2.Rectangle(img, new Rect(edge, 0, img.Width - edge, img.Height), Scalar.All(6), -1);
            if (left > 0)
                Cv2.Rectangle(img, new Rect(0, 0, left, img.Height), Scalar.All(6), -1);
            var detector = LockDetectorFactory.Create(VisionProfile.Load());
            Assert.True(detector.IsPanelVisible(img), $"left={left}");
            Assert.Equal(label.Plates, detector.Detect(img).Positions);
        }
    }

    /// <summary>
    /// Every lock has rust in other places. Adds random brass-coloured spots to the real frames (plate face, background,
    /// right next to a pin) and expects the same reading.
    /// </summary>
    [Theory]
    [MemberData(nameof(LabelledCases))]
    public void Rust_Spots_Do_Not_Change_The_Reading(string file, int height)
    {
        if (file == None || height != 0)
            return;
        var label = JsonSerializer.Deserialize<ScreenshotLabel>(File.ReadAllText(Path.Combine(TestPaths.ScreenshotsDir!, Path.ChangeExtension(file, ".json"))), JsonOptions)!;
        if (!label.Visible || label.Plates is null)
            return;
        using var img = Load(file, 0);
        var detector = new PerspectiveLockDetector(VisionProfile.Load());
        var clean = detector.Detect(img);
        Assert.Equal(label.Plates, clean.Positions);
        var pins = clean.Plates!.Select((p, i) => p.Holes[clean.Positions[i]]).Select(h => new Point2d(h.X + h.Width / 2.0, h.Y + h.Height / 2.0)).ToList();
        var rng = new Random(file.Length * 1000 + label.Plates.Sum());
        double Between(double a, double b) => a + rng.NextDouble() * (b - a);
        var failures = new List<string>();
        // RUST_ROUNDS=100 for a longer run after changing the detector.
        var rounds = int.TryParse(Environment.GetEnvironmentVariable("RUST_ROUNDS"), out var r0) ? r0 : 12;
        for (var i = 0; i < rounds; i++)
        {
            using var rusty = img.Clone();
            var spots = new List<string>();
            for (var n = rng.Next(1, 4); n > 0; n--)
            {
                // Bars run along (0.86, 0.5); the plate face continues below the front bar.
                var kind = rng.Next(3);
                var (origin, along, across) = kind switch
                {
                    0 => (pins[0], Between(-140, 160), Between(20, 120)),    // plate face
                    1 => (pins[^1], Between(-100, 150), Between(-110, -25)), // behind the lock
                    _ => (pins[rng.Next(pins.Count)], rng.Next(2) == 0 ? -12.0 : 12.0, Between(5, 8)), // edge of a bar, next to its pin
                };
                var at = new Point((int)(origin.X + 0.86 * along - 0.5 * across), (int)(origin.Y + 0.5 * along + 0.86 * across));
                var size = kind == 2 ? new Size(rng.Next(2, 4), rng.Next(2, 3)) : new Size(rng.Next(3, 8), rng.Next(3, 6));
                // Mostly the measured colour of rust (saturation 50-66, hue 13-19), sometimes as vivid as brass.
                var vivid = rng.Next(4) == 0;
                var (value, saturation, hue) = (Between(80, 130), vivid ? Between(80, 130) : Between(50, 66), Between(13, 19));
                var blue = value * (1 - saturation / 255);
                var colour = new Scalar(blue, blue + (value - blue) * hue / 30, value);
                Cv2.Ellipse(rusty, at, size, rng.Next(180), 0, 360, colour, -1, LineTypes.AntiAlias);
                spots.Add($"{kind}{(vivid ? "!" : "")}@{at.X},{at.Y}/{size.Width}x{size.Height}");
            }

            var r = detector.Detect(rusty);
            if (!r.MinigameVisible || !r.Positions.SequenceEqual(label.Plates) || (label.Selected is { } s && r.SelectedPlate != s))
                failures.Add($"{string.Join(" ", spots)} -> {r.Diagnostics}");
        }

        Assert.True(failures.Count == 0, $"{failures.Count}/{rounds}\n{string.Join("\n", failures)}");
    }

    public static TheoryData<string, int, int> WindowedCases()
    {
        var data = new TheoryData<string, int, int>();
        foreach (var f in Screenshots(labelledOnly: true))
        {
            data.Add(f, 1920, 991);  // GeForce NOW window: pillarbox (live capture of the App)
            data.Add(f, 1920, 1200); // letterbox
        }

        if (data.Count == 0)
            data.Add(None, 0, 0);
        return data;
    }

    /// <summary>The labelled screenshots shown inside a window with black bars (windowed stream client).</summary>
    [Theory]
    [MemberData(nameof(WindowedCases))]
    public void Labelled_Screenshot_In_Window_With_Black_Bars(string file, int canvasW, int canvasH)
    {
        if (file == None)
            return;
        var label = JsonSerializer.Deserialize<ScreenshotLabel>(File.ReadAllText(Path.Combine(TestPaths.ScreenshotsDir!, Path.ChangeExtension(file, ".json"))), JsonOptions)!;
        using var shot = Load(file, 0);
        using var canvas = ContentRectDetectorTests.Embed(shot, canvasW, canvasH, out var placed);
        var detector = LockDetectorFactory.Create(VisionProfile.Load());
        Assert.Equal(label.Visible, detector.IsPanelVisible(canvas));
        var r = detector.Detect(canvas);
        Assert.Equal(label.Visible, r.MinigameVisible);
        Assert.Equal(canvasW, r.FrameWidth);
        Assert.Equal(canvasH, r.FrameHeight);
        if (!label.Visible)
            return;
        if (label.Plates is not null)
            Assert.Equal(label.Plates, r.Positions);
        if (label.Selected is not null)
            Assert.Equal(label.Selected, r.SelectedPlate);
        if (label.Lockpicks is not null)
            Assert.Equal(label.Lockpicks, r.LockpicksRemaining);

        // Geometry is in full-frame (canvas) coordinates, inside the content.
        Assert.NotNull(r.PanelBounds);
        Assert.True(r.PanelBounds!.Value.X >= placed.X && r.PanelBounds.Value.Right <= placed.Right, $"{r.PanelBounds} vs {placed}");
        Assert.All(r.Plates!.SelectMany(p => p.Holes), h => Assert.True(h.X >= placed.X && h.Y >= placed.Y && h.Right <= placed.Right && h.Bottom <= placed.Bottom));
    }

    [Theory]
    [MemberData(nameof(LockScreenCases))]
    public async Task Lock_Screen_Key_Hints_Are_Read_In_Pillarboxed_Window(string file, int height)
    {
        if (file == None || height != 0 || WindowsOcr.CreateEngine() is null)
            return;
        using var shot = Load(file, 0);
        using var canvas = ContentRectDetectorTests.Embed(shot, 1920, 991, out _);
        using var source = new InMemoryFrameSource(canvas);
        var reader = new KeyHintReader(source, VisionProfile.Load(), new FakeKeyNameResolver());
        var hints = await reader.ReadAsync(CancellationToken.None);
        Assert.True(hints.IsComplete, hints.RawText);
        Assert.Equal(FakeKeyNameResolver.Key("W"), hints.Keys[GameKey.SelectUp]);
        Assert.Equal(FakeKeyNameResolver.Key("A"), hints.Keys[GameKey.MoveLeft]);
    }

    [Theory]
    [MemberData(nameof(LockScreenCases))]
    public void Lock_Screen_Ui_Anchors_Are_Found(string file, int height)
    {
        if (file == None)
            return;
        var profile = VisionProfile.Load();
        using var img = Load(file, height);
        var checker = new PanelVisibilityChecker(profile);
        var scores = checker.Score(img);
        Assert.True(checker.IsVisible(img), string.Join(", ", scores.Select(s => $"{s.Name}={s.Score:0.00}")));
        Assert.True(LockDetectorFactory.Create(profile).IsPanelVisible(img));
    }

    [Theory]
    [MemberData(nameof(LockScreenCases))]
    public async Task Lock_Screen_Key_Hints_Are_Read(string file, int height)
    {
        if (file == None || height is 720 || WindowsOcr.CreateEngine() is null)
            return; // 720p text is too small for reliable OCR of the boxed keycaps
        using var img = Load(file, height);
        using var source = new InMemoryFrameSource(img);
        var reader = new KeyHintReader(source, VisionProfile.Load(), new FakeKeyNameResolver());
        var hints = await reader.ReadAsync(CancellationToken.None);
        Assert.True(hints.IsComplete, hints.RawText);
        Assert.Equal(FakeKeyNameResolver.Key("W"), hints.Keys[GameKey.SelectUp]);
        Assert.Equal(FakeKeyNameResolver.Key("S"), hints.Keys[GameKey.SelectDown]);
        Assert.Equal(FakeKeyNameResolver.Key("A"), hints.Keys[GameKey.MoveLeft]);
        Assert.Equal(FakeKeyNameResolver.Key("D"), hints.Keys[GameKey.MoveRight]);
        Assert.Equal(FakeKeyNameResolver.Key("R"), hints.Keys[GameKey.ResetLock]);
    }

    [Theory]
    [MemberData(nameof(LockScreenCases))]
    public void Fading_Screen_Is_Not_Visible(string file, int height)
    {
        if (file == None || height != 0)
            return;
        using var img = Load(file, 0);
        // Fade-in / fade-out: the whole frame at 40 % brightness.
        using var faded = new Mat();
        img.ConvertTo(faded, -1, 0.4, 0);
        var detector = LockDetectorFactory.Create(VisionProfile.Load());
        Assert.False(detector.IsPanelVisible(faded));
        Assert.False(detector.Detect(faded).MinigameVisible);
    }

    [Fact]
    public void White_Padding_Of_Screenshot_Tool_Is_Stripped()
    {
        using var padded = new Mat(400, 300, MatType.CV_8UC3, Scalar.All(255));
        using (var content = new Mat(padded, new Rect(0, 0, 250, 120)))
            content.SetTo(new Scalar(10, 20, 30));
        var bounds = ImageUtil.ContentBounds(padded);
        Assert.Equal(new Rect(0, 0, 250, 120), bounds);

        using var full = new Mat(100, 100, MatType.CV_8UC3, Scalar.All(30));
        Assert.Equal(new Rect(0, 0, 100, 100), ImageUtil.ContentBounds(full));
    }
}
