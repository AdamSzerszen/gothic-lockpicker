using System.Globalization;
using System.Text;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Profile;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Detection;

/// <summary>
/// Detector for the Gothic 1 Remake 3D lock model. Plates are stacked front (lower-left, index 0) to back; each plate's
/// top bar runs upper-left → lower-right with 7 holes. Pins are fixed on screen, the bars slide under them, so a plate's
/// position = number of holes on its bar between the pin and the bar's upper-left end (0..6, 3 = center, red cap).
/// Pipeline (in the mechanism ROI, normalised to <see cref="PerspectiveSettings.WorkScale"/> x reference scale):
/// 1) UI anchors must be visible (and not fading); 2) pins = brass/red colour blobs; 3) holes = locally dark compact blobs;
/// 4) bar axis angle = angle that best clusters the holes into parallel lines; 5) per pin: holes on the line through the
/// pin base, counted on both sides (left + right = 6 is the consistency check; missing holes are probed in the
/// intensity profile); 6) selected plate = bar with the strongest blue/lavender tint; 7) lockpick count from the badge.
/// Thread-safe; never throws.
/// </summary>
public sealed class PerspectiveLockDetector : ILockDetector
{
    private readonly ILogger _logger;

    public PerspectiveLockDetector(VisionProfile profile, ILogger<PerspectiveLockDetector>? logger = null)
    {
        Profile = profile;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Visibility = new PanelVisibilityChecker(profile, _logger);
        Lockpicks = new LockpickCounter(profile, _logger);
        Content = new ContentRectDetector(profile.Content);
    }

    /// <summary>Finds the video content inside the captured frame (black bars of a windowed stream).</summary>
    public ContentRectDetector Content { get; }

    public VisionProfile Profile { get; }
    public PanelVisibilityChecker Visibility { get; }
    public LockpickCounter Lockpicks { get; }

    /// <summary>Skip the UI-anchor gate (for analysing crops / tests).</summary>
    public bool RequireAnchors { get; init; } = true;

    /// <summary>Append per-plate hole offsets (in pitches) to the diagnostics.</summary>
    public bool VerboseDiagnostics { get; set; }

    /// <summary>When set, intermediate images of every detection are written here (tuning only).</summary>
    public string? DebugDumpDirectory { get; set; }

    private PerspectiveSettings P => Profile.Perspective;

    public bool IsPanelVisible(Mat? frame) => Visibility.IsVisible(frame);
    // (PanelVisibilityChecker crops to the content rectangle itself.)

    public DetectionResult Detect(Mat? frame)
    {
        if (frame is null || frame.IsDisposed || frame.Empty() || frame.Width < 64 || frame.Height < 64 || frame.Depth() != MatType.CV_8U)
            return DetectionResult.NotVisible("empty or invalid frame");
        try
        {
            using var full = ToBgr(frame);
            if (full is null)
                return DetectionResult.NotVisible("unsupported channel count");

            // All geometry is relative to the video content (black bars of a windowed stream are cut off);
            // the result is mapped back to full-frame coordinates.
            var content = Content.Get(full);
            using var bgr = new Mat(full, content);
            return DetectContent(bgr).ToFullFrame(content, full.Width, full.Height);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Perspective detection failed");
            return DetectionResult.NotVisible($"exception: {ex.GetType().Name}: {ex.Message}") with
            {
                FrameWidth = frame.Width,
                FrameHeight = frame.Height,
            };
        }
    }

    private DetectionResult DetectContent(Mat bgr)
    {
        {
            if (RequireAnchors && !Visibility.IsVisibleContent(bgr))
            {
                var scores = Visibility.ScoreContent(bgr);
                return DetectionResult.NotVisible("ui anchors: " + string.Join(", ", scores.Select(s =>
                    string.Create(CultureInfo.InvariantCulture, $"{s.Name}={s.Score:0.00}/c{s.Contrast:0.00}")))) with
                {
                    FrameWidth = bgr.Width,
                    FrameHeight = bgr.Height,
                };
            }

            var result = Analyze(bgr);
            return result with { LockpicksRemaining = result.MinigameVisible ? Lockpicks.ReadContent(bgr) : null };
        }
    }

    private static Mat? ToBgr(Mat frame)
    {
        var bgr = new Mat();
        switch (frame.Channels())
        {
            case 3:
                frame.CopyTo(bgr);
                return bgr;
            case 4:
                Cv2.CvtColor(frame, bgr, ColorConversionCodes.BGRA2BGR);
                return bgr;
            case 1:
                Cv2.CvtColor(frame, bgr, ColorConversionCodes.GRAY2BGR);
                return bgr;
            default:
                bgr.Dispose();
                return null;
        }
    }

    // ------------------------------------------------------------------ data

    internal sealed record Blob(Point2d Center, Point2d Bottom, double Area, bool Red, Rect Box, double Saturation);

    internal sealed record Hole(Point2d Center, double Area);

    internal sealed class PlateReading
    {
        public required Blob Pin;
        public Point2d Base;
        public Point2d Axis; // unit vector along the bar (to the lower-right)
        public double Pitch;
        public List<double> PitchSamples = [];
        public List<double> HoleT = [];
        public List<Point2d> HolePts = [];
        public double GridPhase;
        public double[] SlotScores = [];
        public int Left;
        public int Right;
        public int Position = -1;
        public double Quality;
        public string Note = string.Empty;
        public double Tint;
        public double SortKey;
    }

    // ------------------------------------------------------------------ analysis

    private DetectionResult Analyze(Mat bgr)
    {
        var scaler = UiScaler.For(bgr.Width, bgr.Height, Profile);
        var roi = scaler.MapRect(P.MechanismRoi);
        if (roi.Width < 16 || roi.Height < 16)
            return DetectionResult.NotVisible("mechanism ROI outside frame");
        var k = P.WorkScale;
        var f = k / scaler.Scale; // work px per frame px
        using var roiMat = new Mat(bgr, roi);
        using var work = new Mat();
        Cv2.Resize(roiMat, work, new Size(Math.Max(1, (int)Math.Round(roi.Width * f)), Math.Max(1, (int)Math.Round(roi.Height * f))), 0, 0,
            f >= 1 ? InterpolationFlags.Cubic : InterpolationFlags.Area);
        // Stream compression noise: light smoothing.
        Cv2.GaussianBlur(work, work, new Size(3, 3), 0.8 * k);
        using var hsv = new Mat();
        Cv2.CvtColor(work, hsv, ColorConversionCodes.BGR2HSV);
        using var v = new Mat();
        Cv2.ExtractChannel(hsv, v, 2);
        Dump("work", work);

        var rawPins = FindPins(hsv, k);
        var pins = FindPinRow(rawPins, k);
        var holes = FindHoles(v, k);
        var diag = new StringBuilder();
        diag.Append(CultureInfo.InvariantCulture, $"pins={pins.Count}{(rawPins.Count != pins.Count ? $"(of {rawPins.Count})" : "")} holes={holes.Count}");
        if (pins.Count < Math.Max(1, P.MinPlates) || pins.Count > P.MaxPlates)
            return NotVisible($"{diag} → pin count outside [{P.MinPlates},{P.MaxPlates}]");

        var angle = EstimateAxisAngle(holes, k);
        var axis = new Point2d(Math.Cos(angle * Math.PI / 180), Math.Sin(angle * Math.PI / 180));
        diag.Append(CultureInfo.InvariantCulture, $" angle={angle:0.0}");

        var plates = pins.Select(pin => ReadPlate(pin, holes, axis, k)).ToList();
        // One pitch for all bars (per-bar estimates from a few holes are noisy).
        var allDiffs = plates.SelectMany(pl => pl.PitchSamples).ToList();
        var pitch = allDiffs.Count >= 3 ? LockDetectorMath.Median(allDiffs) : P.HolePitch * k;
        foreach (var pl in plates)
        {
            pl.Pitch = pitch;
            Count(pl, v, k);
            pl.Tint = MeasureTint(work, pl);
        }

        RemoveFalseEnds(plates, holes, k);
        if (plates.Count < Math.Max(1, P.MinPlates))
            return NotVisible($"{diag} → only {plates.Count} pins with a bar");

        // Front (index 0) = lower-left = largest perpendicular offset n = -sin*x + cos*y.
        foreach (var pl in plates)
            pl.SortKey = -axis.Y * pl.Base.X + axis.X * pl.Base.Y;
        plates = plates.OrderByDescending(pl => pl.SortKey).ToList();

        var positions = plates.Select(pl => pl.Position).ToList();
        var reds = plates.Select(pl => pl.Pin.Red).ToList();
        var tints = plates.Select(pl => pl.Tint).ToList();
        var selected = PickSelected(tints, out var selectionClear);

        double ToFrameX(double x) => roi.X + x / f;
        double ToFrameY(double y) => roi.Y + y / f;
        var geometry = new List<PlateGeometry>();
        foreach (var pl in plates)
        {
            var holeRects = new List<PixelRect>(LockConstants.HoleCount);
            var r = Math.Max(2, 0.25 * pl.Pitch) / f;
            for (var s = 0; s < LockConstants.HoleCount; s++)
            {
                var off = (s - Math.Max(0, pl.Position)) * pl.Pitch;
                var cx = ToFrameX(pl.Base.X + off * pl.Axis.X);
                var cy = ToFrameY(pl.Base.Y + off * pl.Axis.Y);
                holeRects.Add(new PixelRect((int)Math.Round(cx - r), (int)Math.Round(cy - r), (int)Math.Round(2 * r), (int)Math.Round(2 * r)));
            }

            var x1 = holeRects.Min(h => h.X);
            var y1 = holeRects.Min(h => h.Y);
            var x2 = holeRects.Max(h => h.Right);
            var y2 = holeRects.Max(h => h.Bottom);
            geometry.Add(new PlateGeometry(new PixelRect(x1, y1, x2 - x1, y2 - y1), holeRects));
        }

        var problems = plates.Select((pl, i) => (pl, i)).Where(x => x.pl.Position < 0).Select(x => $"plate {x.i}: {x.pl.Note}").ToList();
        if (plates.Count >= 3)
        {
            var nn = plates.Select(pl => pl.SortKey).OrderBy(x => x).ToList();
            var gaps = nn.Zip(nn.Skip(1), (a, b) => b - a).ToList();
            var med = LockDetectorMath.Median(gaps);
            // (the fallback for rows whose bars are fitted badly; the pins themselves are evenly spaced by construction)
            if (med > 0 && gaps.Any(g => g > 1.6 * med))
                problems.Add("irregular pin spacing (a pin is hidden / washed out)");
            if (med > 0 && gaps.Any(g => g < 0.4 * med))
                problems.Add("two pins on one bar (a false pin)");
        }

        _lastOrphanNotes = null;
        var orphanBars = CountBarsWithoutPin(plates, holes, k);
        if (orphanBars > 0)
            problems.Add($"{orphanBars} bar(s) without a detected pin at [{_lastOrphanNotes}] bar spacings from the back pin (pins hidden / washed out)");
        var visible = problems.Count == 0;
        var solved = visible && positions.All(p => p == LockConstants.Center)
                     && (!Profile.Solved.RequireAllRed || reds.All(r => r));
        var quality = plates.Count > 0 ? plates.Average(pl => pl.Quality) : 0;
        var confidence = visible ? Math.Clamp(quality * (selectionClear ? 1.0 : 0.8), 0, 1) : 0;

        diag.Append(CultureInfo.InvariantCulture,
            $" pitch={pitch / k:0.0} plates={plates.Count} pos=[{string.Join(",", positions)}] L/R=[{string.Join(" ", plates.Select(pl => $"{pl.Left}/{pl.Right}{pl.Note}"))}] red=[{string.Join(",", reds.Select(b => b ? 1 : 0))}] sel={selected} tint=[{string.Join(",", tints.Select(t => t.ToString("0.0", CultureInfo.InvariantCulture)))}]");
        if (problems.Count > 0)
            diag.Append(" problems: ").Append(string.Join("; ", problems));
        if (VerboseDiagnostics)
        {
            foreach (var pl in plates)
                diag.Append(CultureInfo.InvariantCulture, $"\n   pin@({roi.X + pl.Pin.Center.X / f:0},{roi.Y + pl.Pin.Center.Y / f:0}) sat={pl.Pin.Saturation:0} area={pl.Pin.Area / k / k:0} base@({roi.X + pl.Base.X / f:0},{roi.Y + pl.Base.Y / f:0}) slots=[{string.Join(" ", pl.SlotScores.Select(x => x.ToString("0.0", CultureInfo.InvariantCulture)))}] t/p=[{string.Join(" ", pl.HoleT.Select(t => (t / pl.Pitch).ToString("0.00", CultureInfo.InvariantCulture)))}] at [{string.Join(" ", pl.HolePts.Select(h => $"{roi.X + h.X / f:0},{roi.Y + h.Y / f:0}"))}]");
        }

        var panel = new PixelRect(roi.X, roi.Y, roi.Width, roi.Height);
        return new DetectionResult
        {
            MinigameVisible = visible,
            Positions = visible ? positions : Array.Empty<int>(),
            SelectedPlate = visible ? selected : -1,
            Solved = solved,
            Confidence = confidence,
            FrameWidth = bgr.Width,
            FrameHeight = bgr.Height,
            PanelBounds = panel,
            Plates = geometry,
            Diagnostics = diag.ToString(),
        };

        DetectionResult NotVisible(string why) => DetectionResult.NotVisible(why) with
        {
            FrameWidth = bgr.Width,
            FrameHeight = bgr.Height,
            PanelBounds = new PixelRect(roi.X, roi.Y, roi.Width, roi.Height),
        };
    }

    // ------------------------------------------------------------------ pins

    private List<Blob> FindPins(Mat hsv, double k)
    {
        using var pinMask = RangeMask(hsv, P.PinColors);
        using var redMask = RangeMask(hsv, P.RedCapColors);
        using var mask = new Mat();
        Cv2.BitwiseOr(pinMask, redMask, mask);
        using (var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3)))
        {
            Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel);
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        }

        Dump("pins_mask", mask);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var n = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids, PixelConnectivity.Connectivity8, MatType.CV_32S);
        var minA = P.PinMinArea * k * k;
        var maxA = P.PinMaxArea * k * k;
        var pins = new List<Blob>();
        for (var i = 1; i < n; i++)
        {
            var area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (area < minA || area > maxA)
                continue;
            var box = new Rect(stats.At<int>(i, 0), stats.At<int>(i, 1), stats.At<int>(i, 2), stats.At<int>(i, 3));
            var aspect = Math.Max(box.Width, box.Height) / (double)Math.Max(1, Math.Min(box.Width, box.Height));
            if (aspect > 3.0 || area < 0.35 * box.Width * box.Height)
                continue; // elongated / sparse: lockpick tool, reflections
            using var lab = new Mat(labels, box);
            using var mine = new Mat();
            Cv2.Compare(lab, i, mine, CmpTypes.EQ);
            using var redSub = new Mat(redMask, box);
            using var redMine = new Mat();
            Cv2.BitwiseAnd(mine, redSub, redMine);
            var red = Cv2.CountNonZero(redMine) >= P.RedCapFraction * area;
            var c = new Point2d(centroids.At<double>(i, 0), centroids.At<double>(i, 1));
            // Pin base: bottom of the blob (the pin stands in the hole and sticks up).
            var bottom = new Point2d(c.X, box.Y + box.Height - 0.15 * box.Width);
            using var hsvSub = new Mat(hsv, box);
            pins.Add(new Blob(c, bottom, area, red, box, MedianSaturation(hsvSub, mine)));
        }

        return pins;
    }

    private static double MedianSaturation(Mat hsv, Mat mask)
    {
        var values = new List<double>();
        var (rows, cols) = (hsv.Rows, hsv.Cols);
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < cols; x++)
            {
                if (mask.At<byte>(y, x) != 0)
                    values.Add(hsv.At<Vec3b>(y, x).Item1);
            }
        }

        return LockDetectorMath.Median(values);
    }

    /// <summary>
    /// Rust has the hue and the brightness of the brass pins but is paler (measured in the game: saturation 52-64, pins 82-102).
    /// Finds the pin row, drops the blobs clearly paler than its pins, and searches again among the rest. The limit is
    /// relative, so that the light of the scene does not matter.
    /// </summary>
    private List<Blob> FindPinRow(List<Blob> blobs, double k)
    {
        var row = FilterPinChain(blobs, k);
        if (row.Count < 3)
            return row;
        // Centered pins show a vivid red cap (about 1.25x the saturation of brass): near the end of a lock they would raise the
        // limit above the remaining brass pins, so they only give a lower bound.
        var brass = LockDetectorMath.Median(row.Where(p => !p.Red).Select(p => p.Saturation));
        var red = LockDetectorMath.Median(row.Where(p => p.Red).Select(p => p.Saturation));
        var limit = P.PinMinRelativeSaturation * Math.Max(brass, 0.75 * red);
        var vivid = blobs.Where(p => p.Red || p.Saturation >= limit).ToList();
        return vivid.Count == blobs.Count ? row : FilterPinChain(vivid, k);
    }

    /// <summary>
    /// The pins of the stacked plates form one evenly spaced row (about <see cref="PerspectiveSettings.PinSpacing"/> apart,
    /// the same for every plate count). Finds the row that explains the most blobs, one per place; everything else of pin
    /// colour (lockpick tip, rust spots, the keyhole) is ignored. An empty place inside the row is kept as a gap and
    /// reported by the caller (a washed-out pin).
    /// </summary>
    private List<Blob> FilterPinChain(List<Blob> pins, double k)
    {
        if (pins.Count < 2)
            return pins;
        var minStep = P.PinSpacing * (1 - P.PinSpacingTolerance) * k;
        var maxStep = P.PinSpacing * (1 + P.PinSpacingTolerance) * k;
        var best = new List<Blob>();
        var bestScore = double.MinValue;
        foreach (var a in pins)
        {
            foreach (var b in pins)
            {
                // a → b = one step towards the back: to the upper right.
                var step = new Point2d(b.Center.X - a.Center.X, b.Center.Y - a.Center.Y);
                var length = Distance(a.Center, b.Center);
                if (length < minStep || length > maxStep || step.X <= 0 || step.Y >= 0)
                    continue;
                var places = new Dictionary<int, (Blob Pin, double Cost)>();
                foreach (var p in pins)
                {
                    var dx = p.Center.X - a.Center.X;
                    var dy = p.Center.Y - a.Center.Y;
                    var place = (int)Math.Round((dx * step.X + dy * step.Y) / (length * length));
                    var ex = dx - place * step.X;
                    var ey = dy - place * step.Y;
                    var error = Math.Sqrt(ex * ex + ey * ey);
                    // The step shrinks with the distance (perspective), so farther places are less certain.
                    var tolerance = (P.PinChainTolerance + 2 * Math.Max(0, Math.Abs(place) - 1)) * k;
                    if (Math.Abs(place) >= P.MaxPlates || error > tolerance)
                        continue;
                    // Two blobs at one place (a spot next to the pin): position first, but a much smaller one loses.
                    var cost = error / tolerance - Math.Min(1, p.Area / (100 * k * k));
                    if (!places.TryGetValue(place, out var other) || cost < other.Cost)
                        places[place] = (p, cost);
                }

                // Cut off whatever is separated from the row by more than one empty place.
                var row = new List<(int Place, Blob Pin, double Cost)> { (0, places[0].Pin, places[0].Cost) };
                for (int i = 1, empty = 0; empty < 2; i++)
                {
                    if (places.TryGetValue(i, out var x)) { row.Add((i, x.Pin, x.Cost)); empty = 0; }
                    else empty++;
                }

                for (int i = -1, empty = 0; empty < 2; i--)
                {
                    if (places.TryGetValue(i, out var x)) { row.Insert(0, (i, x.Pin, x.Cost)); empty = 0; }
                    else empty++;
                }

                var gaps = row[^1].Place - row[0].Place + 1 - row.Count;
                var score = row.Count - 0.5 * gaps - 0.1 * row.Average(x => x.Cost);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = row.Select(x => x.Pin).ToList();
                }
            }
        }

        return best;
    }

    private static double Distance(Point2d a, Point2d b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>
    /// Drops spots at the ends of the row that are no pins: a real pin stands among the 7 holes of its own plate, so at least
    /// 4 of the 6 others must be seen. Nothing is dropped when that would leave a bar without a pin.
    /// </summary>
    private void RemoveFalseEnds(List<PlateReading> plates, List<Hole> holes, double k)
    {
        while (plates.Count >= 3)
        {
            // Perpendicular distance between neighbouring bars; the plates are in row order (front to back).
            var bars = plates.Zip(plates.Skip(1), (a, b) => Math.Abs((b.Base.X - a.Base.X) * a.Axis.Y - (b.Base.Y - a.Base.Y) * a.Axis.X)).ToList();
            var spacing = LockDetectorMath.Median(bars);
            bool IsFalse(int i)
            {
                var evidence = plates[i].SlotScores.Count(s => s >= 0.5);
                return evidence <= 3
                    || bars[i == 0 ? 0 : ^1] < 0.4 * spacing; // on the bar of its neighbour
            }

            var removed = false;
            foreach (var i in new[] { 0, plates.Count - 1 }.Where(IsFalse).OrderBy(i => plates[i].Pin.Area))
            {
                var rest = plates.Where((_, j) => j != i).ToList();
                if (CountBarsWithoutPin(rest, holes, k) > CountBarsWithoutPin(plates, holes, k))
                    continue;
                plates.RemoveAt(i);
                removed = true;
                break;
            }

            if (!removed)
                return;
        }
    }

    private static Mat RangeMask(Mat hsv, IEnumerable<HsvRange>? ranges)
    {
        var mask = new Mat(hsv.Size(), MatType.CV_8UC1, Scalar.All(0));
        foreach (var r in ranges ?? [])
        {
            foreach (var (h1, h2) in r.HMin <= r.HMax ? new[] { (r.HMin, r.HMax) } : [(r.HMin, 180), (0, r.HMax)])
            {
                using var m = new Mat();
                Cv2.InRange(hsv, new Scalar(h1, r.SMin, r.VMin), new Scalar(h2, r.SMax, r.VMax), m);
                Cv2.BitwiseOr(mask, m, mask);
            }
        }

        return mask;
    }

    // ------------------------------------------------------------------ holes

    private List<Hole> FindHoles(Mat v, double k)
    {
        using var bh = new Mat();
        var ks = Math.Max(3, (int)Math.Round(P.HoleBlackHatKernel * k)) | 1;
        using (var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(ks, ks)))
            Cv2.MorphologyEx(v, bh, MorphTypes.BlackHat, kernel);
        using var mask = new Mat();
        Cv2.Threshold(bh, mask, P.HoleBlackHatThreshold - 1, 255, ThresholdTypes.Binary);
        using var dark = new Mat();
        Cv2.Threshold(v, dark, P.HoleMaxValue, 255, ThresholdTypes.BinaryInv);
        Cv2.BitwiseAnd(mask, dark, mask);

        // Remove the long dark gaps between bars (they touch the holes near the bar edges): structures that contain a
        // segment of ~2.5 hole pitches along the bar axis are strips, not holes.
        var len = Math.Max(9, (int)Math.Round(2.5 * P.HolePitch * k)) | 1;
        using (var line = new Mat(len, len, MatType.CV_8UC1, Scalar.All(0)))
        {
            var (sin, cos) = Math.SinCos(P.AxisAngleDeg * Math.PI / 180);
            var c = len / 2.0;
            Cv2.Line(line, new Point((int)Math.Round(c - cos * c), (int)Math.Round(c - sin * c)),
                new Point((int)Math.Round(c + cos * c), (int)Math.Round(c + sin * c)), Scalar.All(1), 1);
            using var strips = new Mat();
            Cv2.MorphologyEx(mask, strips, MorphTypes.Open, line);
            using (var grow = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3)))
                Cv2.Dilate(strips, strips, grow);
            Cv2.Subtract(mask, strips, mask);
        }

        using (var open = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5)))
            Cv2.MorphologyEx(mask, mask, MorphTypes.Open, open);
        Dump("holes_mask", mask);

        Cv2.FindContours(mask, out var contours, out var hierarchy, RetrievalModes.CComp, ContourApproximationModes.ApproxNone);
        var minA = P.HoleMinArea * k * k;
        var maxA = P.HoleMaxArea * k * k;
        var holes = new List<Hole>();
        for (var i = 0; i < contours.Length; i++)
        {
            if (hierarchy[i].Parent >= 0 || contours[i].Length < 5)
                continue;
            var area = Cv2.ContourArea(contours[i]);
            if (area < minA || area > maxA)
                continue;
            var rect = Cv2.MinAreaRect(contours[i]);
            var w = Math.Max(rect.Size.Width, rect.Size.Height);
            var h = Math.Max(1, Math.Min(rect.Size.Width, rect.Size.Height));
            if (w / h > P.HoleMaxAspect || area < 0.55 * w * h)
                continue;
            var m = Cv2.Moments(contours[i]);
            if (m.M00 <= 0)
                continue;
            holes.Add(new Hole(new Point2d(m.M10 / m.M00, m.M01 / m.M00), area));
        }

        return holes;
    }

    /// <summary>Angle (degrees) that makes the holes collapse into the sharpest set of parallel lines.</summary>
    private double EstimateAxisAngle(List<Hole> holes, double k)
    {
        if (holes.Count < 4)
            return P.AxisAngleDeg;
        var bin = Math.Max(1, P.LineTolerance * k);
        double best = P.AxisAngleDeg, bestScore = double.MinValue;
        for (var a = P.AxisAngleDeg - P.AxisAngleRange; a <= P.AxisAngleDeg + P.AxisAngleRange + 1e-9; a += 0.5)
        {
            var rad = a * Math.PI / 180;
            var (sin, cos) = Math.SinCos(rad);
            var counts = new Dictionary<int, int>();
            foreach (var h in holes)
            {
                var n = -sin * h.Center.X + cos * h.Center.Y;
                var b = (int)Math.Floor(n / bin);
                counts[b] = counts.GetValueOrDefault(b) + 1;
            }

            // Sum of squares of (bin + neighbour) counts: high when holes line up.
            double score = 0;
            foreach (var (b, c) in counts)
            {
                var s = c + counts.GetValueOrDefault(b + 1);
                score += s * s;
            }

            if (score > bestScore + 1e-9 || (Math.Abs(score - bestScore) < 1e-9 && Math.Abs(a - P.AxisAngleDeg) < Math.Abs(best - P.AxisAngleDeg)))
            {
                bestScore = score;
                best = a;
            }
        }

        return best;
    }

    private PlateReading ReadPlate(Blob pin, List<Hole> holes, Point2d axis, double k)
    {
        var pl = new PlateReading { Pin = pin, Base = pin.Bottom, Axis = axis };
        var maxT = (LockConstants.HoleCount + 0.5) * P.HolePitch * k * (1 + P.HolePitchTolerance);

        var normal = new Point2d(-axis.Y, axis.X);
        double Perp(Point2d p, Point2d origin) => (p.X - origin.X) * normal.X + (p.Y - origin.Y) * normal.Y;
        double Along(Point2d p, Point2d origin) => (p.X - origin.X) * axis.X + (p.Y - origin.Y) * axis.Y;

        // The bar = the line near the pin base that carries the most pitch-spaced holes. Voting instead of averaging the
        // nearby holes: dark spots on the plate face or in the notch would tilt an averaged line.
        var prior = P.HolePitch * k;
        var fitSet = FindBarHoles(holes, pl.Base, axis, k, prior, maxT);
        if (fitSet.Count > 0)
        {
            var offset = LockDetectorMath.Median(fitSet.Select(h => Perp(h.Center, pl.Base)));
            pl.Base = new Point2d(pl.Base.X + offset * normal.X, pl.Base.Y + offset * normal.Y);
        }

        // Refine the bar direction from the plate's own holes (the global angle can be off by a few degrees, which
        // drifts the far slots off the hole centres).
        for (var iter = 0; iter < 2 && fitSet.Count >= 3; iter++)
        {
            var mx = fitSet.Average(h => h.Center.X);
            var my = fitSet.Average(h => h.Center.Y);
            double sxx = 0, sxy = 0, syy = 0;
            foreach (var h in fitSet)
            {
                var dx = h.Center.X - mx;
                var dy = h.Center.Y - my;
                sxx += dx * dx;
                sxy += dx * dy;
                syy += dy * dy;
            }

            var theta = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
            var dir = new Point2d(Math.Cos(theta), Math.Sin(theta));
            if (dir.X < 0)
                dir = new Point2d(-dir.X, -dir.Y);
            var spread = fitSet.Max(h => Along(h.Center, pl.Base)) - fitSet.Min(h => Along(h.Center, pl.Base));
            var deg = Math.Atan2(dir.Y, dir.X) * 180 / Math.PI;
            if (spread < 2 * prior || Math.Abs(deg - P.AxisAngleDeg) > P.AxisAngleRange)
                break;
            axis = dir;
            normal = new Point2d(-axis.Y, axis.X);
            pl.Axis = axis;
            // Project the pin base onto the fitted line.
            var off = (pl.Base.X - mx) * normal.X + (pl.Base.Y - my) * normal.Y;
            pl.Base = new Point2d(pl.Base.X - off * normal.X, pl.Base.Y - off * normal.Y);
            // Second pass without outliers (perpendicular residual > 1.5 ref px).
            fitSet = fitSet.Where(h => Math.Abs(Perp(h.Center, pl.Base)) <= 1.5 * k).ToList();
        }

        var maxBar = (LockConstants.HoleCount - 0.5) * prior;
        var near = holes.Where(h => Math.Abs(Perp(h.Center, pl.Base)) <= P.LineTolerance * k && Math.Abs(Along(h.Center, pl.Base)) <= maxBar).ToList();

        near = near.OrderBy(h => Along(h.Center, pl.Base)).ToList();
        pl.HoleT = near.Select(h => Along(h.Center, pl.Base)).ToList();
        pl.HolePts = near.Select(h => h.Center).ToList();

        // Pitch from consecutive holes.
        var diffs = new List<double>();
        for (var i = 1; i < pl.HoleT.Count; i++)
        {
            var d = pl.HoleT[i] - pl.HoleT[i - 1];
            var n = Math.Round(d / prior);
            if (n >= 1 && n <= 2 && Math.Abs(d / n - prior) <= P.HolePitchTolerance * prior)
                diffs.Add(d / n);
        }

        pl.PitchSamples = diffs;
        return pl;
    }

    /// <summary>
    /// Holes of the pin's bar: tries lines within <see cref="PerspectiveSettings.PinLineTolerance"/> of the pin base and a few
    /// degrees around <paramref name="axis"/>, and returns the holes of the line that hits the most different pitch slots
    /// (ties: smaller distance of the holes from the line).
    /// </summary>
    private List<Hole> FindBarHoles(List<Hole> holes, Point2d pinBase, Point2d axis, double k, double pitch, double maxT)
    {
        var maxOffset = P.PinLineTolerance * k;
        var candidates = holes.Where(h => Distance(h.Center, pinBase) <= maxT + maxOffset).ToList();
        var axisDeg = Math.Atan2(axis.Y, axis.X) * 180 / Math.PI;
        var tolerance = 1.5 * k;
        var best = new List<Hole>();
        var bestResidual = double.MaxValue;
        var slots = new (Hole? Hole, double Residual)[2 * LockConstants.HoleCount + 1];
        for (var deg = axisDeg - 5; deg <= axisDeg + 5 + 1e-9; deg += 0.5)
        {
            var (sin, cos) = Math.SinCos(deg * Math.PI / 180);
            for (var offset = -maxOffset; offset <= maxOffset + 1e-9; offset += k)
            {
                Array.Clear(slots);
                foreach (var h in candidates)
                {
                    var dx = h.Center.X - pinBase.X;
                    var dy = h.Center.Y - pinBase.Y;
                    var residual = Math.Abs(-sin * dx + cos * dy - offset);
                    if (residual > tolerance)
                        continue;
                    var x = (cos * dx + sin * dy) / pitch;
                    var slot = (int)Math.Round(x);
                    // The pitch of the farther bars is shorter, so the outer slots may be off a little more.
                    if (Math.Abs(slot) >= LockConstants.HoleCount || Math.Abs(x - slot) > 0.2 + 0.03 * Math.Abs(slot))
                        continue;
                    ref var entry = ref slots[slot + LockConstants.HoleCount];
                    if (entry.Hole is null || residual < entry.Residual)
                        entry = (h, residual);
                }

                var hit = slots.Where(x => x.Hole is not null).ToList();
                var total = hit.Sum(x => x.Residual);
                if (hit.Count > best.Count || (hit.Count == best.Count && total < bestResidual))
                {
                    best = hit.Select(x => x.Hole!).ToList();
                    bestResidual = total;
                }
            }
        }

        return best;
    }

    private void Count(PlateReading pl, Mat v, double k)
    {
        var p = pl.Pitch;
        var maxTotal = LockConstants.HoleCount - 1;
        // Align the slot grid on the detected holes (the pin-blob bottom is only an approximation of the hole centre).
        var near = pl.HoleT.Where(t => Math.Abs(t) <= 3.5 * p).ToList();
        var gridPhase = near.Count > 0 ? LockDetectorMath.Median(near.Select(t => t - Math.Round(t / p) * p)) : 0;
        if (Math.Abs(gridPhase) > 0.35 * p)
            gridPhase = 0;

        // Per-bar pitch (perspective: farther bars have a shorter pitch): least squares t = phase + idx * pitch, growing
        // outwards from the pin. A hole is only added when it lies on the grid fitted so far, so that false holes beyond
        // the bar end (the notch) cannot stretch the pitch and push the real outer holes off the grid.
        var pts = new List<(int Idx, double T)>();
        foreach (var t in pl.HoleT.OrderBy(Math.Abs))
        {
            var x = (t - gridPhase) / p;
            var idx = (int)Math.Round(x);
            if (Math.Abs(idx) > maxTotal || Math.Abs(x - idx) > 0.25 || pts.Any(q => q.Idx == idx))
                continue;
            pts.Add((idx, t));
            if (pts.Count < 3)
                continue;
            var mi = pts.Average(q => (double)q.Idx);
            var mt = pts.Average(q => q.T);
            var fitted = pts.Sum(q => (q.Idx - mi) * (q.T - mt)) / pts.Sum(q => (q.Idx - mi) * (q.Idx - mi));
            var phase = mt - fitted * mi;
            if (Math.Abs(fitted - pl.Pitch) > P.HolePitchTolerance * pl.Pitch || Math.Abs(phase) > 0.4 * fitted)
            {
                pts.RemoveAt(pts.Count - 1);
                continue;
            }

            p = fitted;
            gridPhase = phase;
        }

        pl.Pitch = p;
        pl.GridPhase = gridPhase;

        // Evidence of a hole for every slot -6..6 relative to the pin: segmented blob on the grid → 1, otherwise the
        // normalised dip depth of the intensity profile (-1..1).
        var scores = new double[2 * maxTotal + 1];
        for (var s = -maxTotal; s <= maxTotal; s++)
        {
            if (s == 0)
                continue;
            var t0 = gridPhase + s * p;
            var segmented = pl.HoleT.Any(t => Math.Abs(t - t0) <= 0.3 * p);
            var dip = DipScore(v, pl, t0);
            // A segmented blob is strong evidence only when the profile confirms a hole in bright metal
            // (dark spots inside the notch hook at the bar end are segmented too).
            scores[s + maxTotal] = segmented ? 0.5 + 0.5 * Math.Max(0, dip) : dip;
        }

        pl.SlotScores = scores;

        // The bar = 7 consecutive slots containing the pin: maximise (evidence inside) - (positive evidence outside).
        var best = -1;
        double bestValue = double.MinValue, second = double.MinValue;
        for (var pos = 0; pos <= maxTotal; pos++)
        {
            double value = 0;
            for (var s = -maxTotal; s <= maxTotal; s++)
            {
                if (s == 0)
                    continue;
                var inside = s >= -pos && s <= maxTotal - pos;
                var sc = scores[s + maxTotal];
                value += inside ? sc : -Math.Max(0, sc);
            }

            if (value > bestValue)
            {
                second = bestValue;
                bestValue = value;
                best = pos;
            }
            else if (value > second)
            {
                second = value;
            }
        }

        pl.Position = best;
        pl.Left = best;
        pl.Right = maxTotal - best;
        var margin = bestValue - second;
        // Typical clear case: margin >= 2 (one hole inside vs. nothing outside on both window edges).
        pl.Quality = Math.Clamp(0.4 + 0.3 * margin, 0, 1);
        if (margin < 0.8)
            pl.Note = "?";
    }

    /// <summary>Hole evidence from the intensity profile at along-axis offset <paramref name="t"/>: (metal - centre) / 60, clamped to -1..1.</summary>
    private static double DipScore(Mat v, PlateReading pl, double t)
    {
        var p = pl.Pitch;
        double Sample(double tt)
        {
            var x = pl.Base.X + tt * pl.Axis.X;
            var y = pl.Base.Y + tt * pl.Axis.Y;
            var r = Math.Max(1, (int)Math.Round(0.12 * p));
            var rect = UiScaler.Clamp(new Rect((int)Math.Round(x) - r, (int)Math.Round(y) - r, 2 * r + 1, 2 * r + 1), v.Width, v.Height);
            if (rect.Width <= 0 || rect.Height <= 0)
                return double.NaN;
            using var sub = new Mat(v, rect);
            return Cv2.Mean(sub).Val0;
        }

        var center = Sample(t);
        var before = Sample(t - 0.5 * p);
        var after = Sample(t + 0.5 * p);
        if (double.IsNaN(center) || double.IsNaN(before) || double.IsNaN(after))
            return -1;
        // Metal must be bright on both sides of a hole (beyond the bar end / in the notch one side is dark).
        var metal = Math.Min(before, after);
        if (metal < 60)
            return -1;
        return Math.Clamp((metal - center - 15) / 45.0, -1, 1);
    }

    /// <summary>
    /// Number of hole rows (bars) that have no pin: holes are clustered into parallel lines (using the plates' refined
    /// axis); a line with at least 4 holes inside or right next to the pin chain but away from every pin's line means a
    /// pin was not detected, so the plate count would be wrong.
    /// </summary>
    [ThreadStatic]
    private static string? _lastOrphanNotes;

    private int CountBarsWithoutPin(List<PlateReading> plates, List<Hole> holes, double k)
    {
        if (plates.Count < 2 || holes.Count < 4)
            return 0;
        var angle = LockDetectorMath.Median(plates.Select(pl => Math.Atan2(pl.Axis.Y, pl.Axis.X)));
        var normal = new Point2d(-Math.Sin(angle), Math.Cos(angle));
        double N(Point2d p) => p.X * normal.X + p.Y * normal.Y;
        var pinN = plates.Select(pl => N(pl.Base)).OrderBy(x => x).ToList();
        var spacing = LockDetectorMath.Median(pinN.Zip(pinN.Skip(1), (a, b) => b - a));
        if (spacing <= 4 * k)
            return 0;
        var gap = 0.35 * spacing;
        var axis = new Point2d(Math.Cos(angle), Math.Sin(angle));
        var sorted = holes.Select(h => (N: N(h.Center), T: h.Center.X * axis.X + h.Center.Y * axis.Y)).OrderBy(x => x.N).ToList();
        var clusters = new List<List<(double N, double T)>>();
        foreach (var h in sorted)
        {
            if (clusters.Count > 0 && h.N - clusters[^1][^1].N <= gap * 0.5)
                clusters[^1].Add(h);
            else
                clusters.Add([h]);
        }

        var pitch = plates[0].Pitch;
        var orphans = 0;
        var notes = new List<string>();
        foreach (var c in clusters.Where(c => c.Count >= 4))
        {
            // A bar shows a run of pitch-spaced holes.
            var ts = c.Select(x => x.T).OrderBy(x => x).ToList();
            var regular = ts.Zip(ts.Skip(1), (a, b) => b - a).Count(d => Math.Abs(d - pitch) <= 0.25 * pitch);
            if (regular < 3)
                continue;
            var cn = LockDetectorMath.Median(c.Select(x => x.N));
            // In front of the front pin only one missing plate is checked (further out is the plate face);
            // behind the back pin several missing back plates are allowed.
            if (cn > pinN[^1] + 1.5 * spacing || cn < pinN[0] - (P.MaxPlates - plates.Count + 0.5) * spacing)
                continue;
            if (pinN.Min(pn => Math.Abs(pn - cn)) > 0.5 * spacing)
            {
                orphans++;
                notes.Add(string.Create(CultureInfo.InvariantCulture, $"{(cn - pinN[0]) / spacing:0.0}"));
            }
        }

        if (notes.Count > 0)
            _lastOrphanNotes = string.Join(",", notes);
        return orphans;
    }

    // ------------------------------------------------------------------ selection

    /// <summary>Mean (B - R) of bright, low-saturation metal pixels between the holes of the plate's bar.</summary>
    private static double MeasureTint(Mat work, PlateReading pl)
    {
        var p = pl.Pitch;
        double sumDiff = 0;
        var count = 0;
        for (var s = -pl.Left; s < pl.Right; s++)
        {
            var tt = (s + 0.5) * p;
            var x = pl.Base.X + tt * pl.Axis.X;
            var y = pl.Base.Y + tt * pl.Axis.Y;
            var r = Math.Max(1, (int)Math.Round(0.15 * p));
            var rect = UiScaler.Clamp(new Rect((int)Math.Round(x) - r, (int)Math.Round(y) - r, 2 * r + 1, 2 * r + 1), work.Width, work.Height);
            if (rect.Width <= 0 || rect.Height <= 0)
                continue;
            using var sub = new Mat(work, rect);
            for (var yy = 0; yy < rect.Height; yy++)
            {
                for (var xx = 0; xx < rect.Width; xx++)
                {
                    var px = sub.At<Vec3b>(yy, xx);
                    var max = Math.Max(px.Item0, Math.Max(px.Item1, px.Item2));
                    if (max < 60)
                        continue; // hole / shadow
                    sumDiff += px.Item0 - px.Item2;
                    count++;
                }
            }
        }

        return count > 0 ? sumDiff / count : double.NaN;
    }

    private int PickSelected(IReadOnlyList<double> tints, out bool clear)
    {
        clear = false;
        var valid = tints.Select((t, i) => (t, i)).Where(x => !double.IsNaN(x.t)).OrderByDescending(x => x.t).ToList();
        if (valid.Count == 0)
            return -1;
        if (valid.Count == 1)
            return valid[0].i;
        if (valid[0].t - valid[1].t < P.SelectionMinMargin)
            return -1;
        clear = true;
        return valid[0].i;
    }

    private void Dump(string name, Mat image)
    {
        var dir = DebugDumpDirectory;
        if (string.IsNullOrEmpty(dir))
            return;
        try
        {
            Directory.CreateDirectory(dir);
            Cv2.ImWrite(Path.Combine(dir, $"persp_{name}.png"), image);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Debug dump failed");
        }
    }
}

internal static class LockDetectorMath
{
    public static double Median(IEnumerable<double> values)
    {
        var a = values.OrderBy(x => x).ToArray();
        if (a.Length == 0)
            return 0;
        return a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
    }
}
