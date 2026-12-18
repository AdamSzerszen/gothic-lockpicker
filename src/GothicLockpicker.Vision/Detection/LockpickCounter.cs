using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Ocr;
using GothicLockpicker.Vision.Profile;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;
using Windows.Media.Ocr;

namespace GothicLockpicker.Vision.Detection;

/// <summary>
/// Reads the remaining-lockpicks number from the badge on the lockpick icon (dark digits on a light box).
/// Digits are segmented and matched against templates (templates/digits/0.png..9.png); when a digit has no
/// matching template the badge is OCR'd (Windows.Media.Ocr). The last value is cached while the badge image
/// does not change, so OCR runs only when the number changes. Thread-safe; never throws.
/// </summary>
public sealed class LockpickCounter
{
    /// <summary>Normalised digit size used for templates and matching.</summary>
    public static readonly Size DigitSize = new(12, 20);
    private const double Upscale = 6;

    private readonly VisionProfile _profile;
    private readonly ILogger _logger;
    private readonly Lazy<IReadOnlyList<(int Digit, Mat Image)>> _templates;
    private readonly Lazy<OcrEngine?> _ocr;
    private readonly object _cacheLock = new();
    private Mat? _cachedBadge;
    private int? _cachedValue;

    public LockpickCounter(VisionProfile profile, ILogger? logger = null)
    {
        _profile = profile;
        _logger = logger ?? NullLogger.Instance;
        _templates = new Lazy<IReadOnlyList<(int, Mat)>>(LoadTemplates);
        _ocr = new Lazy<OcrEngine?>(() => WindowsOcr.CreateEngine(["en-US", "pl"]));
        _content = new ContentRectDetector(profile.Content);
    }

    private readonly ContentRectDetector _content;

    /// <summary>Allow the OCR fallback (slow, ~50 ms; only when templates do not recognise the digits).</summary>
    public bool AllowOcr { get; init; } = true;

    /// <summary>Reads the count from a full captured frame (black bars around the video content are ignored).</summary>
    public int? Read(Mat bgr)
    {
        try
        {
            using var view = new Mat(bgr, _content.Get(bgr));
            return ReadContent(view);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Reading lockpick count failed");
            return null;
        }
    }

    /// <summary>Reads the count from a frame already cropped to the video content.</summary>
    internal int? ReadContent(Mat bgr)
    {
        try
        {
            using var badge = CropBadge(bgr);
            if (badge is null)
                return null;
            lock (_cacheLock)
            {
                if (_cachedBadge is not null && _cachedBadge.Size() == badge.Size())
                {
                    using var diff = new Mat();
                    Cv2.Absdiff(_cachedBadge, badge, diff);
                    if (Cv2.Mean(diff).Val0 < 4)
                        return _cachedValue;
                }
            }

            var value = Recognize(badge);
            lock (_cacheLock)
            {
                _cachedBadge?.Dispose();
                _cachedBadge = badge.Clone();
                _cachedValue = value;
            }

            return value;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Reading lockpick count failed");
            return null;
        }
    }

    /// <summary>Badge ROI (of a content-cropped frame) as gray image at reference scale x 6 (caller disposes), or null.</summary>
    public Mat? CropBadge(Mat bgr)
    {
        var scaler = UiScaler.For(bgr.Width, bgr.Height, _profile);
        var roi = scaler.MapRect(_profile.Perspective.LockpickBadgeRoi);
        if (roi.Width < 8 || roi.Height < 8)
            return null;
        using var crop = new Mat(bgr, roi);
        using var gray = new Mat();
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        var big = new Mat();
        var f = Upscale / scaler.Scale;
        Cv2.Resize(gray, big, new Size(), f, f, InterpolationFlags.Cubic);
        return big;
    }

    /// <summary>Segments the digits of the badge (left to right), each normalised to <see cref="DigitSize"/>. Empty if no badge.</summary>
    public IReadOnlyList<Mat> SegmentDigits(Mat bgr)
    {
        using var badge = CropBadge(bgr);
        return badge is null ? [] : Segment(badge, out _);
    }

    private static List<Mat> Segment(Mat badge, out Rect box)
    {
        box = default;
        // 1) The light box = largest bright component.
        using var bright = new Mat();
        Cv2.Threshold(badge, bright, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        // Cut thin bright structures touching the box (the lockpick drawing): opening with ~2.5 ref px.
        using (var open = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size((int)(2.5 * Upscale) | 1, (int)(2.5 * Upscale) | 1)))
            Cv2.MorphologyEx(bright, bright, MorphTypes.Open, open);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var n = Cv2.ConnectedComponentsWithStats(bright, labels, stats, centroids);
        var best = -1;
        var bestArea = 0;
        for (var i = 1; i < n; i++)
        {
            var a = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (a > bestArea)
            {
                bestArea = a;
                best = i;
            }
        }

        if (best < 0 || bestArea < 0.08 * badge.Width * badge.Height)
            return [];
        box = new Rect(stats.At<int>(best, 0), stats.At<int>(best, 1), stats.At<int>(best, 2), stats.At<int>(best, 3));
        var inset = (int)Math.Round(0.08 * Math.Min(box.Width, box.Height));
        var inner = UiScaler.Clamp(new Rect(box.X + inset, box.Y + inset, box.Width - 2 * inset, box.Height - 2 * inset), badge.Width, badge.Height);
        if (inner.Width < 6 || inner.Height < 6)
            return [];

        // 2) Dark digits inside the box.
        using var sub = new Mat(badge, inner);
        using var dark = new Mat();
        Cv2.Threshold(sub, dark, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);
        // Remove dark blobs touching the box interior's edge (border / shadow) and specks.
        using (var lbl = new Mat())
        using (var st = new Mat())
        using (var ce = new Mat())
        {
            var m = Cv2.ConnectedComponentsWithStats(dark, lbl, st, ce);
            for (var c = 1; c < m; c++)
            {
                var r = new Rect(st.At<int>(c, 0), st.At<int>(c, 1), st.At<int>(c, 2), st.At<int>(c, 3));
                var area = st.At<int>(c, (int)ConnectedComponentsTypes.Area);
                var touches = r.X == 0 || r.Y == 0 || r.Right >= dark.Width || r.Bottom >= dark.Height;
                if (touches || area < 0.01 * dark.Width * dark.Height)
                {
                    using var sel = new Mat();
                    Cv2.Compare(lbl, c, sel, CmpTypes.EQ);
                    dark.SetTo(Scalar.All(0), sel);
                }
            }
        }

        // Digits may touch each other (stream blur, low resolution): take the bounding box of all digit pixels,
        // estimate the digit count from its aspect (a digit is ~0.55 x height wide) and cut at the weakest columns
        // near the expected boundaries.
        var width = dark.Width;
        var parts = new List<Rect>();
        var nz = new Mat();
        Cv2.FindNonZero(dark, nz);
        if (nz.Rows == 0)
        {
            nz.Dispose();
            return [];
        }

        var all = Cv2.BoundingRect(nz);
        nz.Dispose();
        if (all.Height < 0.35 * inner.Height)
            return [];
        using var colSum = new Mat();
        Cv2.Reduce(dark, colSum, ReduceDimension.Row, ReduceTypes.Sum, MatType.CV_32S);
        var colCounts = new int[width];
        for (var x = 0; x < width; x++)
            colCounts[x] = colSum.At<int>(0, x) / 255;
        var count = Math.Clamp((int)Math.Round(all.Width / (0.55 * all.Height)), 1, 3);
        var cuts = new List<int> { all.X };
        for (var d = 1; d < count; d++)
        {
            var target = all.X + d * all.Width / count;
            var radius = Math.Max(1, all.Width / (4 * count));
            var cut = target;
            for (var x = Math.Max(all.X, target - radius); x <= Math.Min(all.Right - 1, target + radius); x++)
            {
                if (colCounts[x] < colCounts[cut])
                    cut = x;
            }

            cuts.Add(cut);
        }

        cuts.Add(all.Right);
        for (var d = 0; d < count; d++)
        {
            var xa = cuts[d];
            var xb = cuts[d + 1];
            if (xb - xa < 2)
                continue;
            parts.Add(new Rect(xa, all.Y, xb - xa, all.Height));
        }

        var digits = new List<Mat>();
        foreach (var r in parts)
        {
            using var d = new Mat(dark, r);
            var norm = new Mat();
            Cv2.Resize(d, norm, DigitSize, 0, 0, InterpolationFlags.Area);
            digits.Add(norm);
        }

        return digits;
    }

    /// <summary>Best template scores of the digits of the last recognition (diagnostics).</summary>
    internal List<double> LastDigitScores { get; } = [];

    private int? Recognize(Mat badge)
    {
        LastDigitScores.Clear();
        var digits = Segment(badge, out var box);
        try
        {
            if (digits.Count == 0 || digits.Count > 3)
                return null;
            var templates = _templates.Value;
            var value = 0;
            var allMatched = templates.Count > 0;
            foreach (var d in digits)
            {
                var bestDigit = -1;
                var bestScore = double.MinValue;
                foreach (var (digit, t) in templates)
                {
                    using var res = new Mat();
                    Cv2.MatchTemplate(d, t, res, TemplateMatchModes.CCoeffNormed);
                    var score = res.At<float>(0, 0);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestDigit = digit;
                    }
                }

                LastDigitScores.Add(bestScore);
                if (bestDigit < 0 || bestScore < _profile.Perspective.DigitTemplateThreshold)
                {
                    allMatched = false;
                    break;
                }

                value = value * 10 + bestDigit;
            }

            if (allMatched)
                return value;
            return AllowOcr ? RecognizeOcr(badge, box) : null;
        }
        finally
        {
            foreach (var d in digits)
                d.Dispose();
        }
    }

    private int? RecognizeOcr(Mat badge, Rect box)
    {
        var engine = _ocr.Value;
        if (engine is null || box.Width <= 0)
            return null;
        using var sub = new Mat(badge, box);
        // Pad with the box colour so the engine sees some margin.
        using var padded = new Mat();
        Cv2.CopyMakeBorder(sub, padded, 20, 20, 20, 20, BorderTypes.Replicate);
        var lines = WindowsOcr.RecognizeAsync(engine, padded, CancellationToken.None).GetAwaiter().GetResult();
        var text = new string(string.Concat(lines.Select(l => l.Text)).Where(char.IsDigit).ToArray());
        return int.TryParse(text, out var v) && text.Length <= 3 ? v : null;
    }

    private IReadOnlyList<(int, Mat)> LoadTemplates()
    {
        var folder = _profile.ResolvePath(_profile.Perspective.DigitTemplatesFolder);
        var list = new List<(int, Mat)>();
        if (folder is null || !Directory.Exists(folder))
            return list;
        foreach (var file in Directory.EnumerateFiles(folder, "*.png"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            // "9.png" or "9_b.png" (several variants per digit allowed).
            if (name.Length == 0 || !char.IsDigit(name[0]) || (name.Length > 1 && name[1] != '_'))
                continue;
            try
            {
                using var img = Cv2.ImDecode(File.ReadAllBytes(file), ImreadModes.Grayscale);
                if (img.Empty())
                    continue;
                var norm = new Mat();
                Cv2.Resize(img, norm, DigitSize, 0, 0, InterpolationFlags.Area);
                list.Add((name[0] - '0', norm));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cannot load digit template {File}", file);
            }
        }

        return list;
    }
}
