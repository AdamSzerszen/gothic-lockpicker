using System.Globalization;
using System.Text;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Profile;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Detection;

/// <summary>
/// Generic "flat rows of holes" detector (used for the synthetic renderer / 2D layouts; NOT the Gothic 1 Remake
/// 3D lock model). Data-driven pipeline (all parameters in <see cref="VisionProfile"/>):
/// locate panel (template or ROI) → normalise to reference scale → find dark circular holes → cluster into rows of
/// 7 equally spaced holes (plates) → find copper/red pin per row → selected plate by blue highlight ratio → solved.
/// Never throws for bad input; failures are reported as not visible with <see cref="DetectionResult.Diagnostics"/>.
/// Thread-safe (stateless apart from the immutable profile and cached template).
/// </summary>
public sealed class RowLockDetector : ILockDetector
{
    private readonly ILogger _logger;
    private readonly Lazy<Mat?> _panelTemplate;

    public RowLockDetector(VisionProfile profile, ILogger<RowLockDetector>? logger = null)
    {
        Profile = profile;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _panelTemplate = new Lazy<Mat?>(LoadPanelTemplate);
        Visibility = new PanelVisibilityChecker(profile, _logger);
    }

    /// <summary>Anchor-based visibility checker used when <see cref="VisibilitySettings.Mode"/> is Anchors / Any.</summary>
    public PanelVisibilityChecker Visibility { get; }

    public VisionProfile Profile { get; }

    /// <summary>
    /// When set, every analysis attempt writes its intermediate images (work image, hole mask, pin masks,
    /// highlight mask) into this directory. For tuning the profile only (slow).
    /// </summary>
    public string? DebugDumpDirectory { get; set; }

    private int _dumpCounter;

    private void Dump(string name, Mat image)
    {
        var dir = DebugDumpDirectory;
        if (string.IsNullOrEmpty(dir))
            return;
        try
        {
            Directory.CreateDirectory(dir);
            Cv2.ImWrite(Path.Combine(dir, $"{Volatile.Read(ref _dumpCounter):D3}_{name}.png"), image);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Debug dump failed");
        }
    }

    /// <summary>Full detection with fallbacks (template, scale search, full frame).</summary>
    public DetectionResult Detect(Mat? frame)
    {
        if (!TryNormalizeInput(frame, out var bgr, out var reason))
            return DetectionResult.NotVisible(reason);

        try
        {
            using (bgr)
                return DetectCore(bgr!);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Detection failed");
            return DetectionResult.NotVisible($"exception: {ex.GetType().Name}: {ex.Message}") with
            {
                FrameWidth = frame?.Width ?? 0,
                FrameHeight = frame?.Height ?? 0,
            };
        }
    }

    /// <summary>
    /// Cheap check used by the watcher, per <see cref="VisibilitySettings.Mode"/>: Anchors = fixed UI templates
    /// (<see cref="PanelVisibilityChecker"/>); Rows = at least <see cref="VisibilitySettings.MinPlates"/> rows of holes
    /// in the panel ROI at reduced resolution (no pins required); Any = either.
    /// </summary>
    public bool IsPanelVisible(Mat? frame)
    {
        var mode = Profile.Visibility.Mode;
        if (mode is VisibilityMode.Anchors or VisibilityMode.Any)
        {
            if (Visibility.IsVisible(frame))
                return true;
            if (mode == VisibilityMode.Anchors)
                return false;
        }

        return IsPanelVisibleByRows(frame);
    }

    private bool IsPanelVisibleByRows(Mat? frame)
    {
        if (!TryNormalizeInput(frame, out var bgr, out _))
            return false;
        try
        {
            using (bgr)
            {
                var scaler = UiScaler.For(bgr!.Width, bgr.Height, Profile);
                var roi = scaler.MapRect(Profile.Panel.Roi);
                if (roi.Width < 8 || roi.Height < 8)
                    return false;
                var a = Analyze(bgr, roi, scaler.Scale, Profile.Visibility.WorkScale, rowsOnly: true);
                return a.RowCount >= Math.Max(1, Profile.Visibility.MinPlates);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Visibility check failed");
            return false;
        }
    }

    private static bool TryNormalizeInput(Mat? frame, out Mat? bgr, out string reason)
    {
        bgr = null;
        reason = string.Empty;
        try
        {
            if (frame is null || frame.IsDisposed || frame.Empty())
            {
                reason = "empty frame";
                return false;
            }

            if (frame.Width < 64 || frame.Height < 64)
            {
                reason = "frame too small";
                return false;
            }

            if (frame.Depth() != MatType.CV_8U)
            {
                reason = "unsupported pixel depth";
                return false;
            }

            var ch = frame.Channels();
            bgr = new Mat();
            switch (ch)
            {
                case 3:
                    frame.CopyTo(bgr);
                    break;
                case 4:
                    Cv2.CvtColor(frame, bgr, ColorConversionCodes.BGRA2BGR);
                    break;
                case 1:
                    Cv2.CvtColor(frame, bgr, ColorConversionCodes.GRAY2BGR);
                    break;
                default:
                    bgr.Dispose();
                    bgr = null;
                    reason = $"unsupported channel count {ch}";
                    return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            bgr?.Dispose();
            bgr = null;
            reason = $"invalid frame: {ex.Message}";
            return false;
        }
    }

    private DetectionResult DetectCore(Mat bgr)
    {
        int fw = bgr.Width, fh = bgr.Height;
        var diag = new StringBuilder();
        Attempt? best = null;

        IEnumerable<(string Label, Rect Roi, double Scale)> Candidates()
        {
            var nominal = UiScaler.For(fw, fh, Profile);
            if (TryLocateByTemplate(bgr, out var tRoi, out var tScale))
                yield return ("template", tRoi, tScale);
            yield return ("roi", nominal.MapRect(Profile.Panel.Roi), nominal.Scale);
            foreach (var f in Profile.Panel.ScaleSearch ?? [])
            {
                if (f <= 0)
                    continue;
                var sc = UiScaler.For(fw, fh, Profile, f);
                yield return ($"roi x{f.ToString("0.##", CultureInfo.InvariantCulture)}", sc.MapRect(Profile.Panel.Roi), sc.Scale);
            }

            if (Profile.Panel.FullFrameFallback)
            {
                yield return ("full", new Rect(0, 0, fw, fh), nominal.Scale);
                foreach (var f in Profile.Panel.ScaleSearch ?? [])
                {
                    if (f > 0)
                        yield return ($"full x{f.ToString("0.##", CultureInfo.InvariantCulture)}", new Rect(0, 0, fw, fh), nominal.Scale * f);
                }
            }
        }

        foreach (var (label, roi, scale) in Candidates())
        {
            if (roi.Width < 16 || roi.Height < 16)
                continue;
            var attempt = Analyze(bgr, roi, scale, 1.0, rowsOnly: false);
            attempt.Label = label;
            if (attempt.Result is { MinigameVisible: true } ok)
            {
                return ok with { Diagnostics = $"[{label}] {ok.Diagnostics}".TrimEnd() };
            }

            diag.Append('[').Append(label).Append("] ").Append(attempt.Reason).Append("; ");
            if (best is null || attempt.RowCount > best.RowCount)
                best = attempt;
        }

        var partial = best?.Result;
        return DetectionResult.NotVisible(diag.ToString().TrimEnd(' ', ';')) with
        {
            FrameWidth = fw,
            FrameHeight = fh,
            PanelBounds = partial?.PanelBounds,
            Plates = partial?.Plates,
            Confidence = 0,
        };
    }

    // ------------------------------------------------------------------ template

    private Mat? LoadPanelTemplate()
    {
        var path = Profile.ResolvePath(Profile.Panel.TemplateFile);
        if (path is null || !File.Exists(path))
            return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            var t = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
            if (t.Empty())
            {
                t.Dispose();
                return null;
            }

            return t;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cannot load panel template {Path}", path);
            return null;
        }
    }

    private bool TryLocateByTemplate(Mat bgr, out Rect roi, out double scale)
    {
        roi = default;
        scale = 0;
        var template = _panelTemplate.Value;
        if (template is null)
            return false;

        const double work = 0.5; // reference px -> work px
        var nominal = UiScaler.For(bgr.Width, bgr.Height, Profile);
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        double bestScore = double.MinValue;
        Rect bestRect = default;
        double bestScale = 0;
        var factors = new List<double> { 1.0 };
        factors.AddRange((Profile.Panel.ScaleSearch ?? []).Where(f => f > 0));
        foreach (var f in factors)
        {
            var s = nominal.Scale * f;
            var toWork = work / s;
            using var small = new Mat();
            Cv2.Resize(gray, small, new Size(), toWork, toWork, InterpolationFlags.Area);
            using var t = new Mat();
            Cv2.Resize(template, t, new Size(), work, work, InterpolationFlags.Area);
            if (t.Width < 4 || t.Height < 4 || t.Width >= small.Width || t.Height >= small.Height)
                continue;
            using var res = new Mat();
            Cv2.MatchTemplate(small, t, res, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(res, out _, out var maxVal, out _, out var maxLoc);
            if (maxVal > bestScore)
            {
                bestScore = maxVal;
                bestScale = s;
                bestRect = new Rect((int)(maxLoc.X / toWork), (int)(maxLoc.Y / toWork), (int)(t.Width / toWork), (int)(t.Height / toWork));
            }
        }

        if (bestScore < Profile.Panel.TemplateThreshold)
            return false;
        var pad = (int)(Profile.Panel.TemplatePadding * bestScale);
        roi = UiScaler.Clamp(new Rect(bestRect.X - pad, bestRect.Y - pad, bestRect.Width + 2 * pad, bestRect.Height + 2 * pad), bgr.Width, bgr.Height);
        scale = bestScale;
        return roi.Width > 0 && roi.Height > 0;
    }

    // ------------------------------------------------------------------ analysis

    internal sealed record Hole(double X, double Y, double R);

    internal sealed record PinBlob(double X, double Y, double Area, bool Red);

    private sealed class Row
    {
        public required List<(int Col, Hole Hole)> Inliers;
        public double X0;
        public double D;
        public double Y;
        public double R;
        public int ColMin => Inliers.Min(i => i.Col);
        public int ColMax => Inliers.Max(i => i.Col);
        public PinBlob? Pin;
        public int PinCol;
        public double PinColDistance;
        public int Slot0;
        public bool Ambiguous;
        public double SlotX(int slot) => X0 + (Slot0 + slot) * D;
    }

    internal sealed class Attempt
    {
        public string Label = string.Empty;
        public int RowCount;
        public string Reason = string.Empty;
        public DetectionResult? Result;
    }

    /// <param name="frame">BGR frame.</param>
    /// <param name="roi">Search region in frame pixels.</param>
    /// <param name="uiScale">Frame pixels per reference pixel.</param>
    /// <param name="workScale">Processing pixels per reference pixel (1 = reference resolution).</param>
    /// <param name="rowsOnly">Stop after row detection (visibility check).</param>
    internal Attempt Analyze(Mat frame, Rect roi, double uiScale, double workScale, bool rowsOnly)
    {
        var p = Profile;
        var attempt = new Attempt();
        var f = workScale / uiScale; // work px per frame px
        using var roiMat = new Mat(frame, roi);
        using var work = new Mat();
        var interp = f < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear;
        var workSize = new Size(Math.Max(1, (int)Math.Round(roi.Width * f)), Math.Max(1, (int)Math.Round(roi.Height * f)));
        Cv2.Resize(roiMat, work, workSize, 0, 0, interp);
        var k = workScale;
        if (DebugDumpDirectory is not null)
        {
            Interlocked.Increment(ref _dumpCounter);
            Dump("work", work);
        }

        using var hsv = new Mat();
        Cv2.CvtColor(work, hsv, ColorConversionCodes.BGR2HSV);
        using var v = new Mat();
        Cv2.ExtractChannel(hsv, v, 2);

        var holes = p.Holes.Method == HoleMethod.Hough ? FindHolesHough(work, v, k) : FindHolesContours(v, k);
        if (holes.Count < 3)
        {
            attempt.Reason = $"holes={holes.Count}";
            return attempt;
        }

        var rows = BuildRows(holes, k, out var spacing);
        attempt.RowCount = rows.Count;
        if (rows.Count == 0)
        {
            attempt.Reason = $"holes={holes.Count} rows=0";
            return attempt;
        }

        if (rowsOnly)
        {
            attempt.Reason = $"rows={rows.Count}";
            return attempt;
        }

        var pitch = rows.Count >= 2 ? Median(rows.Zip(rows.Skip(1), (a, b) => b.Y - a.Y)) : spacing * 1.3;

        // Pins.
        using var normalMask = InRange(hsv, p.Pins.Normal);
        using var redMask = InRange(hsv, p.Pins.Centered);
        Dump("pin_normal_mask", normalMask);
        Dump("pin_red_mask", redMask);
        var pins = FindPins(normalMask, redMask, k);
        AssignPins(rows, pins, pitch);

        var minHoles = Math.Max(2, p.Rows.MinHolesPerRow);
        rows = rows.Where(r => r.Inliers.Count + (r.Pin is not null && r.Inliers.All(i => i.Col != r.PinCol) ? 1 : 0) >= minHoles).ToList();
        attempt.RowCount = rows.Count;
        if (rows.Count == 0)
        {
            attempt.Reason = $"holes={holes.Count} no complete rows";
            return attempt;
        }

        ResolveSlots(rows, work.Width / 2.0);

        // Selection.
        using var blueMask = InRange(hsv, p.Selection.Highlight);
        Dump("highlight_mask", blueMask);
        var ratios = rows.Select(r => HighlightRatio(blueMask, r, pitch)).ToList();

        // Bottom -> top ordering (rows are sorted by y ascending = top first).
        var ordered = Enumerable.Range(0, rows.Count).Reverse().ToList();

        double ToFrameX(double x) => roi.X + x / f;
        double ToFrameY(double y) => roi.Y + y / f;

        var plates = new List<PlateGeometry>();
        var positions = new List<int>();
        var reds = new List<bool>();
        var problems = new List<string>();
        double pinQuality = 0, slotQuality = 0;
        var ambiguous = 0;
        for (var oi = 0; oi < ordered.Count; oi++)
        {
            var r = rows[ordered[oi]];
            var half = Math.Min(p.Rows.PlateHalfHeightFactor * r.D, 0.48 * pitch);
            var margin = p.Rows.PlateSideMarginFactor * r.D;
            var bx1 = ToFrameX(r.SlotX(0) - margin);
            var bx2 = ToFrameX(r.SlotX(LockConstants.HoleCount - 1) + margin);
            var by1 = ToFrameY(r.Y - half);
            var by2 = ToFrameY(r.Y + half);
            var holesRects = new List<PixelRect>(LockConstants.HoleCount);
            for (var s = 0; s < LockConstants.HoleCount; s++)
            {
                var cx = ToFrameX(r.SlotX(s));
                var cy = ToFrameY(r.Y);
                var rr = r.R / f;
                holesRects.Add(new PixelRect((int)Math.Round(cx - rr), (int)Math.Round(cy - rr), (int)Math.Round(2 * rr), (int)Math.Round(2 * rr)));
            }

            plates.Add(new PlateGeometry(new PixelRect((int)bx1, (int)by1, (int)Math.Round(bx2 - bx1), (int)Math.Round(by2 - by1)), holesRects));
            if (r.Pin is null)
            {
                problems.Add($"no pin in plate {oi}");
                positions.Add(-1);
                reds.Add(false);
            }
            else
            {
                positions.Add(Math.Clamp(r.PinCol - r.Slot0, 0, LockConstants.HoleCount - 1));
                reds.Add(r.Pin.Red);
                pinQuality += 1 - 0.5 * Math.Min(1, r.PinColDistance / Math.Max(1e-6, p.Pins.MaxColumnDistance));
            }

            var observed = r.Inliers.Select(i => i.Col).Append(r.Pin is null ? int.MinValue : r.PinCol)
                .Where(c => c >= r.Slot0 && c < r.Slot0 + LockConstants.HoleCount).Distinct().Count();
            slotQuality += observed / (double)LockConstants.HoleCount;
            if (r.Ambiguous)
                ambiguous++;
        }

        var orderedRatios = ordered.Select(i => ratios[i]).ToList();
        var selected = PickSelected(orderedRatios, out var selectionClear);

        var panel = Union(plates.Select(pl => pl.Bounds));
        var panelPad = (int)Math.Round(0.5 * spacing / f);
        var panelBounds = panel is { } pb
            ? UiScaler.ToPixelRect(UiScaler.Clamp(new Rect(pb.X - panelPad, pb.Y - panelPad, pb.Width + 2 * panelPad, pb.Height + 2 * panelPad), frame.Width, frame.Height))
            : (PixelRect?)null;

        var n = rows.Count;
        var countOk = n >= p.Rows.MinPlates && n <= Math.Min(p.Rows.MaxPlates, LockConstants.MaxPlates);
        if (!countOk)
            problems.Add($"plate count {n} outside [{p.Rows.MinPlates},{p.Rows.MaxPlates}]");

        var visible = countOk && problems.Count == 0;
        var allCentered = positions.All(x => x == LockConstants.Center);
        var solved = visible
                     && (!p.Solved.RequireAllCentered || allCentered)
                     && (!p.Solved.RequireAllRed || reds.All(x => x))
                     && (p.Solved.RequireAllCentered || p.Solved.RequireAllRed);

        var confidence = 0.0;
        if (visible)
        {
            confidence = (slotQuality / n) * (pinQuality / n) * (selectionClear ? 1.0 : 0.8) * Math.Pow(0.85, ambiguous);
            confidence = Math.Clamp(confidence, 0, 1);
        }

        var info = string.Create(CultureInfo.InvariantCulture,
            $"plates={n} pos=[{string.Join(",", positions)}] sel={selected} red=[{string.Join(",", reds.Select(b => b ? 1 : 0))}] spacing={spacing / k:0.#}ref holes={holes.Count} ambiguous={ambiguous} blue=[{string.Join(",", orderedRatios.Select(x => x.ToString("0.###", CultureInfo.InvariantCulture)))}]");
        if (problems.Count > 0)
            info += " problems: " + string.Join(", ", problems);

        attempt.Reason = info;
        attempt.Result = new DetectionResult
        {
            MinigameVisible = visible,
            Positions = visible ? positions : Array.Empty<int>(),
            SelectedPlate = visible ? selected : -1,
            Solved = solved,
            Confidence = confidence,
            FrameWidth = frame.Width,
            FrameHeight = frame.Height,
            PanelBounds = panelBounds,
            Plates = plates,
            Diagnostics = info,
        };
        return attempt;
    }

    // ------------------------------------------------------------------ holes

    private List<Hole> FindHolesContours(Mat v, double k)
    {
        var h = Profile.Holes;
        using var mask = new Mat(v.Size(), MatType.CV_8UC1, Scalar.All(255));
        if (h.MaxValue < 255)
        {
            using var dark = new Mat();
            Cv2.Threshold(v, dark, h.MaxValue, 255, ThresholdTypes.BinaryInv);
            Cv2.BitwiseAnd(mask, dark, mask);
        }

        if (h.BlackHatThreshold > 0)
        {
            var ks = Odd(h.BlackHatKernel * k);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(ks, ks));
            using var bh = new Mat();
            Cv2.MorphologyEx(v, bh, MorphTypes.BlackHat, kernel);
            using var bhMask = new Mat();
            Cv2.Threshold(bh, bhMask, h.BlackHatThreshold - 1, 255, ThresholdTypes.Binary);
            Cv2.BitwiseAnd(mask, bhMask, mask);
        }

        using (var open = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3)))
            Cv2.MorphologyEx(mask, mask, MorphTypes.Open, open);
        Dump("holes_mask", mask);

        // CComp: top level = outer boundaries of every component, even components lying inside a hole of another
        // one (holes inside a plate inside a dark panel region). Only those outer boundaries are hole candidates.
        Cv2.FindContours(mask, out var contours, out var hierarchy, RetrievalModes.CComp, ContourApproximationModes.ApproxNone);
        var rMin = h.MinRadius * k;
        var rMax = h.MaxRadius * k;
        var result = new List<Hole>();
        for (var ci = 0; ci < contours.Length; ci++)
        {
            var c = contours[ci];
            if (hierarchy[ci].Parent >= 0 || c.Length < 5)
                continue;
            var area = Cv2.ContourArea(c);
            if (area <= 0)
                continue;
            Cv2.MinEnclosingCircle(c, out var center, out var radius);
            if (radius < rMin || radius > rMax)
                continue;
            var perimeter = Cv2.ArcLength(c, true);
            var circularity = perimeter > 0 ? 4 * Math.PI * area / (perimeter * perimeter) : 0;
            // Pixelated small contours under-estimate circularity; relax for tiny radii.
            var minCirc = h.MinCircularity * (radius < 6 ? 0.85 : 1.0);
            if (circularity < minCirc)
                continue;
            var fill = area / (Math.PI * radius * radius);
            if (fill < h.MinFillRatio)
                continue;
            var m = Cv2.Moments(c);
            var cx = m.M00 > 0 ? m.M10 / m.M00 : center.X;
            var cy = m.M00 > 0 ? m.M01 / m.M00 : center.Y;
            result.Add(new Hole(cx, cy, Math.Sqrt(area / Math.PI)));
        }

        return result;
    }

    private List<Hole> FindHolesHough(Mat work, Mat v, double k)
    {
        var h = Profile.Holes;
        using var gray = new Mat();
        Cv2.CvtColor(work, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.GaussianBlur(gray, gray, new Size(5, 5), 1.5);
        var rMin = Math.Max(1, (int)Math.Floor(h.MinRadius * k));
        var rMax = Math.Max(rMin + 1, (int)Math.Ceiling(h.MaxRadius * k));
        var circles = Cv2.HoughCircles(gray, HoughModes.Gradient, 1, Math.Max(2, Profile.Rows.MinSpacing * k * 0.8), h.HoughParam1, h.HoughParam2, rMin, rMax);
        var result = new List<Hole>();
        foreach (var c in circles)
        {
            var r = Math.Max(1, (int)(c.Radius * 0.7));
            var rect = UiScaler.Clamp(new Rect((int)(c.Center.X - r), (int)(c.Center.Y - r), 2 * r, 2 * r), v.Width, v.Height);
            if (rect.Width <= 0 || rect.Height <= 0)
                continue;
            using var sub = new Mat(v, rect);
            if (Cv2.Mean(sub).Val0 > h.MaxValue)
                continue;
            result.Add(new Hole(c.Center.X, c.Center.Y, c.Radius));
        }

        return result;
    }

    // ------------------------------------------------------------------ rows

    private List<Row> BuildRows(List<Hole> holes, double k, out double spacing)
    {
        var rp = Profile.Rows;
        spacing = 0;
        var medianR = Median(holes.Select(h => h.R));
        var yTol = Math.Max(2, rp.RowYToleranceFactor * medianR);

        // 1) Group by Y.
        var groups = new List<List<Hole>>();
        foreach (var hole in holes.OrderBy(h => h.Y))
        {
            var g = groups.Count > 0 ? groups[^1] : null;
            if (g is not null && Math.Abs(hole.Y - g.Average(x => x.Y)) <= yTol)
                g.Add(hole);
            else
                groups.Add([hole]);
        }

        // 2) Dedupe within a row and estimate global spacing.
        var minSp = rp.MinSpacing * k;
        var maxSp = rp.MaxSpacing * k;
        for (var i = 0; i < groups.Count; i++)
        {
            var sorted = groups[i].OrderBy(h => h.X).ToList();
            var dedup = new List<Hole>();
            foreach (var h in sorted)
            {
                if (dedup.Count > 0 && h.X - dedup[^1].X < minSp * 0.5)
                {
                    if (h.R > dedup[^1].R)
                        dedup[^1] = h;
                    continue;
                }

                dedup.Add(h);
            }

            groups[i] = dedup;
        }

        var diffs = groups.Where(g => g.Count >= 3)
            .SelectMany(g => g.Zip(g.Skip(1), (a, b) => b.X - a.X))
            .Where(dx => dx >= minSp && dx <= maxSp * 2.2)
            .ToList();
        if (diffs.Count == 0)
            return [];
        var d0 = Median(diffs.Where(dx => dx <= maxSp).DefaultIfEmpty(diffs.Min()));
        var tol = rp.SpacingTolerance;
        var normalized = new List<double>();
        foreach (var dx in diffs)
        {
            var n = Math.Round(dx / d0);
            if (n >= 1 && n <= 6 && Math.Abs(dx / n - d0) <= tol * d0)
                normalized.Add(dx / n);
        }

        var d = normalized.Count > 0 ? Median(normalized) : d0;
        if (d < minSp || d > maxSp)
            return [];
        spacing = d;

        // 3) Fit a 7-column grid to each row.
        var rows = new List<Row>();
        var minInliers = Math.Max(2, rp.MinHolesPerRow - 1);
        foreach (var g in groups)
        {
            if (g.Count < minInliers)
                continue;
            var row = FitRow(g, d, tol);
            if (row is null || row.Inliers.Count < minInliers)
                continue;
            if (Math.Abs(row.D - d) > tol * d)
                continue;
            rows.Add(row);
        }

        return rows.OrderBy(r => r.Y).ToList();
    }

    private static Row? FitRow(List<Hole> holes, double d, double tol)
    {
        List<(int Col, Hole Hole)>? best = null;
        double bestResidual = double.MaxValue;
        foreach (var anchor in holes)
        {
            var byCol = new Dictionary<int, (Hole Hole, double Res)>();
            foreach (var h in holes)
            {
                var t = (h.X - anchor.X) / d;
                var c = (int)Math.Round(t);
                var res = Math.Abs(t - c);
                if (res > tol)
                    continue;
                if (!byCol.TryGetValue(c, out var existing) || existing.Res > res)
                    byCol[c] = (h, res);
            }

            // Keep the 7-column window with most inliers.
            var cols = byCol.Keys.OrderBy(c => c).ToList();
            List<int>? window = null;
            foreach (var start in cols)
            {
                var w = cols.Where(c => c >= start && c < start + LockConstants.HoleCount).ToList();
                if (window is null || w.Count > window.Count)
                    window = w;
            }

            if (window is null)
                continue;
            var inl = window.Select(c => (c, byCol[c].Hole)).ToList();
            var residual = window.Sum(c => byCol[c].Res);
            if (best is null || inl.Count > best.Count || (inl.Count == best.Count && residual < bestResidual))
            {
                best = inl;
                bestResidual = residual;
            }
        }

        if (best is null || best.Count == 0)
            return null;

        // Normalise columns to start at 0 and least-squares fit x = x0 + c*d.
        var min = best.Min(b => b.Col);
        var inliers = best.Select(b => (b.Col - min, b.Hole)).ToList();
        double rowD = d, x0;
        var distinct = inliers.Select(i => i.Item1).Distinct().Count();
        if (distinct >= 2)
        {
            var mc = inliers.Average(i => (double)i.Item1);
            var mx = inliers.Average(i => i.Hole.X);
            var cov = inliers.Sum(i => (i.Item1 - mc) * (i.Hole.X - mx));
            var var = inliers.Sum(i => (i.Item1 - mc) * (i.Item1 - mc));
            rowD = var > 0 ? cov / var : d;
            x0 = mx - rowD * mc;
        }
        else
        {
            x0 = inliers[0].Hole.X - inliers[0].Item1 * d;
        }

        return new Row
        {
            Inliers = inliers,
            X0 = x0,
            D = rowD,
            Y = Median(inliers.Select(i => i.Hole.Y)),
            R = Median(inliers.Select(i => i.Hole.R)),
        };
    }

    // ------------------------------------------------------------------ pins

    private static Mat InRange(Mat hsv, IEnumerable<HsvRange>? ranges)
    {
        var mask = new Mat(hsv.Size(), MatType.CV_8UC1, Scalar.All(0));
        foreach (var r in ranges ?? [])
        {
            if (r.HMin <= r.HMax)
            {
                AddRange(r.HMin, r.HMax);
            }
            else
            {
                AddRange(r.HMin, 180);
                AddRange(0, r.HMax);
            }

            void AddRange(int h1, int h2)
            {
                using var m = new Mat();
                Cv2.InRange(hsv, new Scalar(h1, r.SMin, r.VMin), new Scalar(h2, r.SMax, r.VMax), m);
                Cv2.BitwiseOr(mask, m, mask);
            }
        }

        return mask;
    }

    private List<PinBlob> FindPins(Mat normalMask, Mat redMask, double k)
    {
        var pp = Profile.Pins;
        using var combined = new Mat();
        Cv2.BitwiseOr(normalMask, redMask, combined);
        using (var open = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3)))
            Cv2.MorphologyEx(combined, combined, MorphTypes.Open, open);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var n = Cv2.ConnectedComponentsWithStats(combined, labels, stats, centroids, PixelConnectivity.Connectivity8, MatType.CV_32S);
        var minArea = pp.MinArea * k * k;
        var maxArea = pp.MaxArea * k * k;
        var result = new List<PinBlob>();
        for (var i = 1; i < n; i++)
        {
            var area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (area < minArea || area > maxArea)
                continue;
            var box = new Rect(stats.At<int>(i, 0), stats.At<int>(i, 1), stats.At<int>(i, 2), stats.At<int>(i, 3));
            using var lab = new Mat(labels, box);
            using var mine = new Mat();
            Cv2.Compare(lab, i, mine, CmpTypes.EQ);
            using var redSub = new Mat(redMask, box);
            using var redMine = new Mat();
            Cv2.BitwiseAnd(mine, redSub, redMine);
            var redCount = Cv2.CountNonZero(redMine);
            result.Add(new PinBlob(centroids.At<double>(i, 0), centroids.At<double>(i, 1), area, redCount * 2 > area));
        }

        return result;
    }

    private void AssignPins(List<Row> rows, List<PinBlob> pins, double pitch)
    {
        var maxDist = Profile.Pins.MaxColumnDistance;
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var top = i > 0 ? (rows[i - 1].Y + r.Y) / 2 : r.Y - pitch / 2;
            var bottom = i < rows.Count - 1 ? (r.Y + rows[i + 1].Y) / 2 : r.Y + pitch / 2;
            var holeCols = r.Inliers.Select(x => x.Col).ToHashSet();
            int colMin = r.ColMin, colMax = r.ColMax;
            PinBlob? best = null;
            int bestCol = 0;
            double bestDist = 0, bestScore = double.MinValue;
            foreach (var pin in pins)
            {
                if (pin.Y < top || pin.Y >= bottom)
                    continue;
                var t = (pin.X - r.X0) / r.D;
                var c = (int)Math.Round(t);
                var dist = Math.Abs(t - c);
                if (dist > maxDist)
                    continue;
                if (Math.Max(colMax, c) - Math.Min(colMin, c) > LockConstants.HoleCount - 1)
                    continue;
                // Prefer a pin covering a missing hole, then the larger blob.
                var score = pin.Area * (holeCols.Contains(c) ? 0.6 : 1.0) * (1 - 0.5 * dist);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = pin;
                    bestCol = c;
                    bestDist = dist;
                }
            }

            r.Pin = best;
            r.PinCol = bestCol;
            r.PinColDistance = bestDist;
        }
    }

    // ------------------------------------------------------------------ slots

    /// <summary>Chooses which observed column is slot 0 for every row.</summary>
    private static void ResolveSlots(List<Row> rows, double centerX)
    {
        var anchorsX = new List<double>();
        foreach (var r in rows)
        {
            var (lo, hi) = ObservedSpan(r);
            if (hi - lo == LockConstants.HoleCount - 1)
            {
                r.Slot0 = lo;
                anchorsX.Add(r.X0 + lo * r.D);
            }
        }

        var refX0 = anchorsX.Count > 0 ? Median(anchorsX) : double.NaN;
        foreach (var r in rows)
        {
            var (lo, hi) = ObservedSpan(r);
            if (hi - lo == LockConstants.HoleCount - 1)
                continue;
            r.Ambiguous = true;
            var bestSlot = lo;
            var bestCost = double.MaxValue;
            for (var s0 = hi - (LockConstants.HoleCount - 1); s0 <= lo; s0++)
            {
                double cost;
                if (!double.IsNaN(refX0))
                    cost = Math.Abs(r.X0 + s0 * r.D - refX0);
                else
                    cost = Math.Abs(r.X0 + (s0 + LockConstants.Center) * r.D - centerX);
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestSlot = s0;
                }
            }

            r.Slot0 = bestSlot;
        }
    }

    private static (int Lo, int Hi) ObservedSpan(Row r)
    {
        var cols = r.Inliers.Select(i => i.Col).ToList();
        if (r.Pin is not null)
            cols.Add(r.PinCol);
        return (cols.Min(), cols.Max());
    }

    // ------------------------------------------------------------------ selection

    private double HighlightRatio(Mat blueMask, Row r, double pitch)
    {
        var sp = Profile.Selection;
        var half = Math.Min(Profile.Rows.PlateHalfHeightFactor * r.D, 0.48 * pitch) + sp.ExpandFactor * r.D;
        var margin = (Profile.Rows.PlateSideMarginFactor + sp.ExpandFactor) * r.D;
        var x1 = r.X0 + r.Slot0 * r.D - margin;
        var x2 = r.X0 + (r.Slot0 + LockConstants.HoleCount - 1) * r.D + margin;
        var rect = UiScaler.Clamp(new Rect((int)x1, (int)(r.Y - half), (int)(x2 - x1), (int)(2 * half)), blueMask.Width, blueMask.Height);
        if (rect.Width <= 0 || rect.Height <= 0)
            return 0;
        using var sub = new Mat(blueMask, rect);
        return Cv2.CountNonZero(sub) / (double)(rect.Width * rect.Height);
    }

    private int PickSelected(IReadOnlyList<double> ratios, out bool clear)
    {
        clear = false;
        if (ratios.Count == 0)
            return -1;
        var best = 0;
        for (var i = 1; i < ratios.Count; i++)
        {
            if (ratios[i] > ratios[best])
                best = i;
        }

        if (ratios[best] < Profile.Selection.MinRatio)
            return -1;
        var second = ratios.Where((_, i) => i != best).DefaultIfEmpty(0).Max();
        if (second > 0 && ratios[best] < Profile.Selection.MinMargin * second)
            return -1;
        clear = true;
        return best;
    }

    // ------------------------------------------------------------------ helpers

    private static int Odd(double v)
    {
        var i = Math.Max(3, (int)Math.Round(v));
        return i % 2 == 0 ? i + 1 : i;
    }

    internal static double Median(IEnumerable<double> values)
    {
        var a = values.OrderBy(x => x).ToArray();
        if (a.Length == 0)
            return 0;
        return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
    }

    private static PixelRect? Union(IEnumerable<PixelRect> rects)
    {
        int x1 = int.MaxValue, y1 = int.MaxValue, x2 = int.MinValue, y2 = int.MinValue;
        var any = false;
        foreach (var r in rects)
        {
            any = true;
            x1 = Math.Min(x1, r.X);
            y1 = Math.Min(y1, r.Y);
            x2 = Math.Max(x2, r.Right);
            y2 = Math.Max(y2, r.Bottom);
        }

        return any ? new PixelRect(x1, y1, x2 - x1, y2 - y1) : null;
    }
}
