using GothicLockpicker.Vision.Detection;
using GothicLockpicker.Vision.Profile;

namespace GothicLockpicker.Vision.Tests;

public class ProfileTests
{
    [Fact]
    public void Shipped_Json_Matches_Code_Defaults()
    {
        var file = Path.Combine(AppContext.BaseDirectory, VisionProfile.DefaultFileName);
        Assert.True(File.Exists(file), "vision-profile.json must be copied to the output directory");
        var fromJson = VisionProfile.LoadFile(file);
        Assert.Equal(new VisionProfile().ToJson(), fromJson.ToJson());
    }

    [Fact]
    public void Embedded_Default_Matches_File()
    {
        var embedded = VisionProfile.LoadEmbeddedDefault();
        Assert.Equal(new VisionProfile().ToJson(), embedded.ToJson());
        Assert.Equal("Perspective", embedded.Detector);
        Assert.Equal(VisibilityMode.Anchors, embedded.Visibility.Mode);
    }

    [Fact]
    public void Load_Without_Path_Uses_File_Next_To_Exe()
    {
        var p = VisionProfile.Load();
        Assert.Equal("gothic-remake-1080p", p.Name);
        Assert.Equal(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), p.BaseDirectory?.TrimEnd(Path.DirectorySeparatorChar));
    }

    [Fact]
    public void Anchor_Templates_Are_Copied_To_Output()
    {
        var p = VisionProfile.Load();
        Assert.NotEmpty(p.Visibility.Anchors);
        foreach (var a in p.Visibility.Anchors)
            Assert.True(File.Exists(p.ResolvePath(a.TemplateFile)), a.TemplateFile);
        Assert.Equal(3, new PanelVisibilityChecker(p).LoadedAnchorCount);
    }

    [Fact]
    public void Custom_Profile_With_Comments_And_Partial_Content_Loads()
    {
        var dir = Directory.CreateTempSubdirectory("glp-profile");
        try
        {
            var path = Path.Combine(dir.FullName, "custom.json");
            File.WriteAllText(path, """
                // comment
                {
                  "name": "custom", // trailing comment
                  "Detector": "Row",
                  "Rows": { "MinPlates": 4, },
                  "Visibility": { "Mode": "rows" },
                }
                """);
            var p = VisionProfile.Load(path);
            Assert.Equal("custom", p.Name);
            Assert.Equal(4, p.Rows.MinPlates);
            Assert.Equal(VisibilityMode.Rows, p.Visibility.Mode);
            Assert.Equal(new HoleSettings(), p.Holes); // untouched sections keep defaults
            Assert.Equal(dir.FullName, p.BaseDirectory);
            Assert.Equal(Path.Combine(dir.FullName, "templates", "x.png"), p.ResolvePath("templates/x.png"));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Missing_Custom_Profile_Throws()
    {
        Assert.ThrowsAny<IOException>(() => VisionProfile.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json")));
    }

    [Fact]
    public void Round_Trip_Preserves_Values()
    {
        var p = Synth.Profile;
        var back = VisionProfile.FromJson(p.ToJson());
        Assert.Equal(p.ToJson(), back.ToJson());
    }

    [Theory]
    [InlineData(1920, 1080, 1.0, 560, 120, 800, 800)]
    [InlineData(1280, 720, 2.0 / 3, 373, 80, 533, 533)]
    [InlineData(2560, 1440, 4.0 / 3, 747, 160, 1067, 1067)]
    [InlineData(3840, 2160, 2.0, 1120, 240, 1600, 1600)]
    [InlineData(3440, 1440, 4.0 / 3, 1187, 160, 1067, 1067)] // 21:9: horizontally centered
    [InlineData(1440, 1080, 1.0, 320, 120, 800, 800)] // 4:3
    public void Scaler_Maps_Centered_Rect(int w, int h, double scale, int x, int y, int rw, int rh)
    {
        var s = UiScaler.For(w, h, new VisionProfile());
        Assert.Equal(scale, s.Scale, 6);
        var r = s.MapRectUnclamped(new RefRect(560, 120, 800, 800));
        Assert.InRange(r.X, x - 1, x + 1);
        Assert.InRange(r.Y, y - 1, y + 1);
        Assert.InRange(r.Width, rw - 1, rw + 1);
        Assert.InRange(r.Height, rh - 1, rh + 1);
    }

    [Fact]
    public void Scaler_Anchors_And_Clamping()
    {
        var s = UiScaler.For(3440, 1440, new VisionProfile());
        var right = s.MapRectUnclamped(new RefRect(1820, 0, 100, 100, HorizontalAnchor.Right, VerticalAnchor.Top));
        Assert.InRange(right.X, 3306, 3308);
        var left = s.MapRectUnclamped(new RefRect(10, 1000, 100, 80, HorizontalAnchor.Left, VerticalAnchor.Bottom));
        Assert.InRange(left.X, 12, 14);
        Assert.InRange(left.Y, 1332, 1334);

        var clamped = s.MapRect(new RefRect(-500, -500, 400, 400));
        Assert.True(clamped.Width == 0 || clamped.Height == 0);

        var factor = UiScaler.For(1920, 1080, new VisionProfile(), 0.5);
        var half = factor.MapRectUnclamped(new RefRect(960, 540, 100, 100));
        Assert.Equal(960, half.X);
        Assert.Equal(540, half.Y);
        Assert.Equal(50, half.Width);
    }

    [Fact]
    public void Factory_Falls_Back_To_Row_For_Unknown_Detector()
    {
        var d = LockDetectorFactory.Create(new VisionProfile() with { Detector = "DoesNotExist" });
        Assert.IsType<RowLockDetector>(d);
        Assert.IsType<RowLockDetector>(LockDetectorFactory.Create(Synth.Profile));
    }

    [Fact]
    public void Factory_Creates_Perspective_Detector_For_Default_Profile()
    {
        Assert.IsType<PerspectiveLockDetector>(LockDetectorFactory.Create(new VisionProfile()));
        Assert.IsType<PerspectiveLockDetector>(LockDetectorFactory.Create(VisionProfile.Load()));
    }

    [Fact]
    public void Factory_Uses_Registered_Detector()
    {
        var name = "Test-" + Guid.NewGuid();
        var fake = new RowLockDetector(Synth.Profile);
        LockDetectorFactory.Register(name, (_, _) => fake);
        Assert.True(LockDetectorFactory.IsRegistered(name));
        Assert.Same(fake, LockDetectorFactory.Create(Synth.Profile with { Detector = name }));
    }
}
