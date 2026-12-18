using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Profile;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Synthetic;

/// <summary>One control hint: keys followed by a label, e.g. (["W","S"], "Wybierz").</summary>
public sealed record SyntheticHint(IReadOnlyList<string> Keys, string Label);

/// <summary>Parameters of a synthetic minigame frame.</summary>
public sealed record SyntheticLockOptions
{
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    /// <summary>Pin position per plate, index 0 = bottom plate. Empty = no minigame (background only).</summary>
    public IReadOnlyList<int> Positions { get; init; } = [0, 5, 2, 6, 1];
    /// <summary>Selected (blue) plate, -1 = none.</summary>
    public int Selected { get; init; }
    /// <summary>Draw centered pins red and popped up (as the game does).</summary>
    public bool RedWhenCentered { get; init; } = true;
    /// <summary>Additional UI scale factor (1 = UE default scaling by height).</summary>
    public double UiScaleFactor { get; init; } = 1.0;
    /// <summary>Panel offset in reference pixels.</summary>
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }
    public IReadOnlyList<SyntheticHint>? Hints { get; init; } = DefaultHints;
    /// <summary>Draw keys as keycap boxes instead of "W/S Label" text.</summary>
    public bool KeycapHints { get; init; }
    public int Seed { get; init; } = 1;
    /// <summary>Gaussian noise sigma (0 = none).</summary>
    public double Noise { get; init; } = 4;
    /// <summary>Random dark circles in the background (outside the panel).</summary>
    public int Distractors { get; init; } = 6;

    public static IReadOnlyList<SyntheticHint> DefaultHints { get; } =
    [
        new(["W", "S"], "Wybierz"),
        new(["A", "D"], "Przesuń"),
        new(["R"], "Reset"),
    ];
}

/// <summary>
/// Draws a fake flat-2D lockpicking minigame consistent with <see cref="CreateProfile"/> (NOT with the real
/// Gothic 1 Remake layout, which is a 3D lock model); test harness for the generic pipeline. Geometry in 1080p reference pixels: hole spacing 56, hole radius 14, row pitch 70,
/// panel centered at (960, 500); hints centered at y=950. Scaled by height/1080, centered horizontally.
/// </summary>
public static class SyntheticLockRenderer
{
    public const double RefWidth = 1920, RefHeight = 1080;
    public const double CenterX = 960, CenterY = 500;
    public const double HoleSpacing = 56, HoleRadius = 14, PinRadius = 17, RowPitch = 70, PlateHeight = 44, PlateSidePad = 40;
    public const double HintCenterY = 950, HintTextHeight = 30;

    private static readonly Scalar PanelColor = new(38, 44, 50);
    private static readonly Scalar PanelBorder = new(25, 70, 110);
    private static readonly Scalar PlateColor = new(105, 115, 125);
    private static readonly Scalar PlateEdge = new(60, 66, 72);
    private static readonly Scalar HoleColor = new(16, 16, 18);
    private static readonly Scalar Copper = new(40, 115, 195);
    private static readonly Scalar CopperHighlight = new(110, 180, 235);
    private static readonly Scalar Red = new(35, 35, 205);
    private static readonly Scalar RedHighlight = new(95, 95, 240);
    private static readonly Scalar Blue = new(235, 150, 40);
    private static readonly Scalar HintTextColor = new(225, 225, 225);

    /// <summary>
    /// Vision profile matching the synthetic layout: <see cref="Detection.RowLockDetector"/> ("Row"), panel and hint ROIs of the
    /// synthetic frame, visibility by rows of holes. Everything else = <see cref="VisionProfile"/> defaults.
    /// </summary>
    public static VisionProfile CreateProfile()
    {
        var d = new VisionProfile();
        return d with
        {
            Name = "synthetic",
            Detector = "Row",
            BaseDirectory = AppContext.BaseDirectory,
            Panel = d.Panel with { Roi = new RefRect(560, 120, 800, 800) },
            Visibility = d.Visibility with { Mode = VisibilityMode.Rows },
            Hints = d.Hints with { Roi = new RefRect(360, 880, 1200, 140), Upscale = 3.0 },
        };
    }

    /// <summary>Renders a BGR frame. Caller owns the returned Mat.</summary>
    public static Mat Render(SyntheticLockOptions o)
    {
        var mat = new Mat(o.Height, o.Width, MatType.CV_8UC3);
        var rnd = new Random(o.Seed);
        DrawBackground(mat, rnd);
        var s = o.Height / RefHeight * o.UiScaleFactor;

        Point2d Map(double x, double y) => new(o.Width / 2.0 + (x + o.OffsetX - RefWidth / 2) * s, o.Height / 2.0 + (y + o.OffsetY - RefHeight / 2) * s);
        Point P(double x, double y)
        {
            var p = Map(x, y);
            return new Point((int)Math.Round(p.X), (int)Math.Round(p.Y));
        }

        int L(double v) => Math.Max(1, (int)Math.Round(v * s));

        var n = o.Positions.Count;
        Rect panelRect = default;
        if (n > 0)
        {
            var halfH = ((n - 1) * RowPitch + PlateHeight) / 2 + 50;
            var halfW = 3 * HoleSpacing + PlateSidePad + 60;
            var tl = P(CenterX - halfW, CenterY - halfH);
            var br = P(CenterX + halfW, CenterY + halfH);
            panelRect = new Rect(tl.X, tl.Y, br.X - tl.X, br.Y - tl.Y);
        }

        DrawDistractors(mat, rnd, o.Distractors, panelRect, s);

        if (n > 0)
        {
            Cv2.Rectangle(mat, panelRect, PanelColor, -1);
            Cv2.Rectangle(mat, panelRect, PanelBorder, L(6));

            for (var i = 0; i < n; i++)
            {
                var y = RowY(i, n);
                var x1 = CenterX - 3 * HoleSpacing - PlateSidePad;
                var x2 = CenterX + 3 * HoleSpacing + PlateSidePad;
                var plateRect = new Rect(P(x1, y - PlateHeight / 2), new Size(L(x2 - x1), L(PlateHeight)));
                var selected = i == o.Selected;
                Cv2.Rectangle(mat, plateRect, PlateColor, -1);
                // Slight top bevel.
                Cv2.Line(mat, P(x1, y - PlateHeight / 2 + 2), P(x2, y - PlateHeight / 2 + 2), new Scalar(140, 150, 160), L(2));
                Cv2.Rectangle(mat, plateRect, PlateEdge, L(2));
                if (selected)
                {
                    var e = L(5);
                    var glow = new Rect(plateRect.X - e, plateRect.Y - e, plateRect.Width + 2 * e, plateRect.Height + 2 * e);
                    Cv2.Rectangle(mat, glow, Blue, L(4));
                }

                for (var hole = 0; hole < LockConstants.HoleCount; hole++)
                {
                    var hx = HoleX(hole);
                    Cv2.Circle(mat, P(hx, y), L(HoleRadius), HoleColor, -1, LineTypes.AntiAlias);
                }

                var pos = Math.Clamp(o.Positions[i], 0, LockConstants.HoleCount - 1);
                var px = HoleX(pos);
                if (pos == LockConstants.Center && o.RedWhenCentered)
                {
                    // Popped-up red pin.
                    var lift = 10;
                    Cv2.Rectangle(mat, new Rect(P(px - 10, y - lift), new Size(L(20), L(lift))), new Scalar(30, 30, 160), -1);
                    Cv2.Circle(mat, P(px, y - lift), L(PinRadius), Red, -1, LineTypes.AntiAlias);
                    Cv2.Circle(mat, P(px - 5, y - lift - 5), L(6), RedHighlight, -1, LineTypes.AntiAlias);
                }
                else
                {
                    Cv2.Circle(mat, P(px, y), L(PinRadius), Copper, -1, LineTypes.AntiAlias);
                    Cv2.Circle(mat, P(px - 5, y - 5), L(6), CopperHighlight, -1, LineTypes.AntiAlias);
                }
            }

            if (o.Hints is { Count: > 0 } hints)
                DrawHints(mat, hints, o.KeycapHints, P, L, s);
        }

        if (o.Noise > 0)
            AddNoise(mat, o.Noise, o.Seed);
        return mat;
    }

    /// <summary>Reference Y of plate <paramref name="index"/> (0 = bottom) for <paramref name="count"/> plates.</summary>
    public static double RowY(int index, int count) => CenterY + ((count - 1) / 2.0 - index) * RowPitch;

    public static double HoleX(int position) => CenterX + (position - LockConstants.Center) * HoleSpacing;

    private static void DrawBackground(Mat mat, Random rnd)
    {
        // Vertical gradient (dark greenish-brown "world"), plus a few soft blobs.
        using var small = new Mat(9, 16, MatType.CV_8UC3);
        for (var y = 0; y < 9; y++)
        {
            for (var x = 0; x < 16; x++)
            {
                var b = 30 + rnd.Next(30);
                var g = 45 + rnd.Next(40);
                var r = 50 + rnd.Next(40);
                small.Set(y, x, new Vec3b((byte)b, (byte)g, (byte)r));
            }
        }

        Cv2.Resize(small, mat, mat.Size(), 0, 0, InterpolationFlags.Cubic);
    }

    private static void DrawDistractors(Mat mat, Random rnd, int count, Rect panel, double s)
    {
        for (var i = 0; i < count; i++)
        {
            var r = (int)Math.Max(2, (8 + rnd.Next(20)) * s);
            var x = rnd.Next(mat.Width);
            var y = rnd.Next(mat.Height);
            var inflated = new Rect(panel.X - r, panel.Y - r, panel.Width + 2 * r, panel.Height + 2 * r);
            if (panel.Width > 0 && inflated.Contains(new Point(x, y)))
                continue;
            var c = rnd.Next(3) switch
            {
                0 => new Scalar(15, 15, 15),
                1 => new Scalar(40, 110, 190),
                _ => new Scalar(200, 140, 40),
            };
            Cv2.Circle(mat, new Point(x, y), r, c, -1, LineTypes.AntiAlias);
        }
    }

    private static void DrawHints(Mat mat, IReadOnlyList<SyntheticHint> hints, bool keycaps, Func<double, double, Point> p, Func<double, int> l, double s)
    {
        var textH = l(HintTextHeight);
        var gap = l(40);
        // Measure all items.
        var widths = new List<int>();
        foreach (var h in hints)
            widths.Add(MeasureHint(h, keycaps, textH));
        var total = widths.Sum() + gap * (hints.Count - 1);
        var center = p(CenterX, HintCenterY);
        var barRect = new Rect(center.X - total / 2 - l(20), center.Y - textH, total + l(40), textH * 2);
        barRect = Profile.UiScaler.Clamp(barRect, mat.Width, mat.Height);
        if (barRect.Width > 0 && barRect.Height > 0)
        {
            using var bar = new Mat(mat, barRect);
            using var dark = new Mat(bar.Size(), bar.Type(), new Scalar(15, 15, 15));
            Cv2.AddWeighted(bar, 0.3, dark, 0.7, 0, bar);
        }

        var x = center.X - total / 2;
        var top = center.Y - textH * 2 / 3;
        for (var i = 0; i < hints.Count; i++)
        {
            DrawHint(mat, hints[i], keycaps, new Point(x, top), textH, s);
            x += widths[i] + gap;
        }
    }

    private static string PlainText(SyntheticHint h) => h.Keys.Count > 0 ? $"{string.Join("/", h.Keys)} {h.Label}" : h.Label;

    private static int MeasureHint(SyntheticHint h, bool keycaps, int textH)
    {
        if (!keycaps)
            return GdiText.Measure(PlainText(h), textH, bold: true).Width;
        var w = 0;
        foreach (var k in h.Keys)
            w += KeycapWidth(k, textH) + textH / 4;
        return w + textH / 4 + GdiText.Measure(h.Label, textH, bold: true).Width;
    }

    private static int KeycapWidth(string key, int textH) => Math.Max(textH + textH / 3, GdiText.Measure(key, textH, true).Width + textH / 2);

    private static void DrawHint(Mat mat, SyntheticHint h, bool keycaps, Point topLeft, int textH, double s)
    {
        if (!keycaps)
        {
            GdiText.Draw(mat, PlainText(h), topLeft, textH, HintTextColor, bold: true);
            return;
        }

        var x = topLeft.X;
        foreach (var k in h.Keys)
        {
            var w = KeycapWidth(k, textH);
            var box = new Rect(x, topLeft.Y - textH / 6, w, textH + textH / 3);
            Cv2.Rectangle(mat, box, new Scalar(200, 200, 200), -1);
            Cv2.Rectangle(mat, box, new Scalar(90, 90, 90), Math.Max(1, (int)(2 * s)));
            var size = GdiText.Measure(k, textH, true);
            GdiText.Draw(mat, k, new Point(x + (w - size.Width) / 2, topLeft.Y + (textH - size.Height) / 2), textH, new Scalar(20, 20, 20), bold: true);
            x += w + textH / 4;
        }

        GdiText.Draw(mat, h.Label, new Point(x + textH / 4, topLeft.Y), textH, HintTextColor, bold: true);
    }

    private static void AddNoise(Mat mat, double sigma, int seed)
    {
        using var noise = new Mat(mat.Size(), MatType.CV_16SC3);
        var rng = new RNG((ulong)(seed * 7919 + 17));
        rng.Fill(noise, DistributionType.Normal, new Scalar(0, 0, 0), new Scalar(sigma, sigma, sigma));
        using var wide = new Mat();
        mat.ConvertTo(wide, MatType.CV_16SC3);
        Cv2.Add(wide, noise, wide);
        wide.ConvertTo(mat, MatType.CV_8UC3);
    }
}
