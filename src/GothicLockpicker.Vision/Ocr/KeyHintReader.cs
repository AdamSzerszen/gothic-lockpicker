using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Profile;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;
using Windows.Media.Ocr;

namespace GothicLockpicker.Vision.Ocr;

/// <summary>
/// Reads the minigame's control hints from the screen: crops the hint ROI (scaled), normalises to reference scale,
/// upscales / inverts, runs Windows.Media.Ocr, optionally adds keycap icons found by template matching
/// (templates/keys/&lt;KeyName&gt;.png), and parses the text with <see cref="KeyHintParser"/>.
/// Falls back to OCR of the whole frame when the ROI yields an incomplete result. Never throws (except cancellation).
/// </summary>
public sealed class KeyHintReader : IKeyHintReader
{
    private readonly IFrameSource _source;
    private readonly VisionProfile _profile;
    private readonly ILogger _logger;
    private readonly Lazy<OcrEngine?> _engine;
    private readonly Lazy<IReadOnlyList<(string Name, Mat Image)>> _keyTemplates;
    private readonly SemaphoreSlim _ocrLock = new(1, 1);

    public KeyHintReader(IFrameSource source, VisionProfile profile, IKeyNameResolver resolver, ILogger<KeyHintReader>? logger = null)
    {
        _source = source;
        _profile = profile;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Parser = new KeyHintParser(profile, resolver);
        _engine = new Lazy<OcrEngine?>(() => WindowsOcr.CreateEngine(profile.Hints.OcrLanguages));
        _keyTemplates = new Lazy<IReadOnlyList<(string, Mat)>>(LoadKeyTemplates);
        _content = new ContentRectDetector(profile.Content);
    }

    private readonly ContentRectDetector _content;

    public KeyHintParser Parser { get; }

    /// <summary>OCR language actually used, or null when OCR is unavailable.</summary>
    public string? OcrLanguage => _engine.Value?.RecognizerLanguage?.LanguageTag;

    public async Task<KeyHints> ReadAsync(CancellationToken ct)
    {
        CapturedFrame? frame;
        try
        {
            frame = _source.TryCapture();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Capture for key hints failed");
            return KeyHints.Empty;
        }

        if (frame is null)
            return KeyHints.Empty with { RawText = "no frame" };
        using (frame)
            return await ReadFromFrameAsync(frame.Image, ct).ConfigureAwait(false);
    }

    /// <summary>Reads hints from an already captured BGR frame.</summary>
    public async Task<KeyHints> ReadFromFrameAsync(Mat frame, CancellationToken ct)
    {
        try
        {
            // OCR is sensitive to glyph size: try the configured upscale, then a larger and a smaller one; keep the best parse.
            KeyHints hints = KeyHints.Empty;
            foreach (var multiplier in UpscaleVariants)
            {
                var lines = await RecognizeLinesAsync(frame, fullFrame: false, ct, multiplier).ConfigureAwait(false);
                var parsed = Parser.Parse(lines);
                if (parsed.Confidence > hints.Confidence || hints.Keys.Count == 0)
                    hints = parsed;
                if (hints.IsComplete && hints.Confidence >= 0.999)
                    break;
            }

            if (hints.IsComplete || !_profile.Hints.FullFrameFallback)
                return hints;

            var fullLines = await RecognizeLinesAsync(frame, fullFrame: true, ct).ConfigureAwait(false);
            var full = Parser.Parse(fullLines);
            if (full.Keys.Count == 0)
                return hints;
            // A complete, contradiction-free reading beats a partial one: filling its gaps could assign one key twice.
            if (full.IsComplete)
                return full with { Confidence = Math.Round(full.Confidence * 0.9, 3), RawText = $"{hints.RawText} || {full.RawText}" };

            // ROI results win; the full-frame pass only fills gaps (slightly less trusted).
            var merged = new Dictionary<GameKey, KeyBinding>(hints.Keys);
            foreach (var (k, v) in full.Keys)
                merged.TryAdd(k, v);
            var confidence = Math.Max(hints.Confidence, KeyHintParser.ScoreKeys(merged) * 0.9);
            return new KeyHints(merged, Math.Round(confidence, 3), $"{hints.RawText} || {full.RawText}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reading key hints failed");
            return KeyHints.Empty with { RawText = $"error: {ex.Message}" };
        }
    }

    private static readonly double[] UpscaleVariants = [1.0, 1.5, 0.67];

    /// <summary>OCR lines of the hint ROI (or the whole frame), with template-matched keycaps inserted as "[Name]" words.</summary>
    /// <param name="upscaleMultiplier">Multiplies <see cref="HintSettings.Upscale"/> (ROI only).</param>
    public async Task<IReadOnlyList<string>> RecognizeLinesAsync(Mat frame, bool fullFrame, CancellationToken ct, double upscaleMultiplier = 1.0)
    {
        var engine = _engine.Value;
        if (engine is null)
        {
            _logger.LogWarning("Windows OCR is not available (no OCR language installed)");
            return [];
        }

        if (frame.Empty() || frame.Width < 16 || frame.Height < 16)
            return [];

        // Geometry is relative to the video content (black bars of a windowed stream are cut off).
        using var contentView = new Mat(frame, _content.Get(frame));
        frame = contentView;
        var scaler = UiScaler.For(frame.Width, frame.Height, _profile);
        var roi = fullFrame ? new Rect(0, 0, frame.Width, frame.Height) : scaler.MapRect(_profile.Hints.Roi);
        if (roi.Width < 8 || roi.Height < 8)
            return [];

        using var crop = new Mat(frame, roi);
        using var gray = new Mat();
        if (crop.Channels() == 3)
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        else if (crop.Channels() == 4)
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGRA2GRAY);
        else
            crop.CopyTo(gray);

        // Normalise to reference scale, then upscale (full frame: reference scale only, it's large already).
        var factor = (fullFrame ? 1.0 : Math.Max(0.5, _profile.Hints.Upscale * upscaleMultiplier)) / scaler.Scale;
        using var scaled = new Mat();
        Cv2.Resize(gray, scaled, new Size(), factor, factor, factor >= 1 ? InterpolationFlags.Cubic : InterpolationFlags.Area);

        var keycaps = fullFrame ? [] : MatchKeycaps(scaled, factor * scaler.Scale);

        using var ocrInput = new Mat();
        if (_profile.Hints.Invert && !fullFrame)
            Cv2.BitwiseNot(scaled, ocrInput);
        else
            scaled.CopyTo(ocrInput);

        IReadOnlyList<OcrLine> lines;
        await _ocrLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lines = await WindowsOcr.RecognizeAsync(engine, ocrInput, ct).ConfigureAwait(false);
        }
        finally
        {
            _ocrLock.Release();
        }

        return MergeWithKeycaps(lines, keycaps);
    }

    private static IReadOnlyList<string> MergeWithKeycaps(IReadOnlyList<OcrLine> lines, IReadOnlyList<OcrWord> keycaps)
    {
        if (keycaps.Count == 0)
            return lines.Select(l => l.Text).ToList();

        var groups = lines.Select(l => l.Words.Where(w => !keycaps.Any(k => Overlaps(k.Bounds, w.Bounds))).ToList()).ToList();
        foreach (var k in keycaps)
        {
            // The line whose vertical span contains the keycap centre and which is horizontally nearest.
            var idx = -1;
            var bestGap = double.MaxValue;
            var cy = k.Bounds.Y + k.Bounds.Height / 2;
            for (var i = 0; i < lines.Count; i++)
            {
                var b = Bounds(lines[i].Words);
                if (cy < b.Y || cy > b.Y + b.Height)
                    continue;
                var gap = Math.Max(0, Math.Max(b.X - (k.Bounds.X + k.Bounds.Width), k.Bounds.X - (b.X + b.Width)));
                if (gap < bestGap)
                {
                    bestGap = gap;
                    idx = i;
                }
            }

            if (idx < 0)
            {
                groups.Add([k]);
                lines = [.. lines, new OcrLine([k])];
            }
            else
            {
                groups[idx].Add(k);
            }
        }

        return groups.Where(g => g.Count > 0).Select(g => string.Join(' ', g.OrderBy(w => w.Bounds.X).Select(w => w.Text))).ToList();
    }

    private static bool Overlaps(Rect2d a, Rect2d b)
    {
        var x = Math.Max(0, Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X));
        var y = Math.Max(0, Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y));
        var inter = x * y;
        return inter > 0.5 * Math.Min(a.Width * a.Height, b.Width * b.Height);
    }

    private static Rect2d Bounds(IReadOnlyList<OcrWord> words)
    {
        var x1 = words.Min(w => w.Bounds.X);
        var y1 = words.Min(w => w.Bounds.Y);
        var x2 = words.Max(w => w.Bounds.X + w.Bounds.Width);
        var y2 = words.Max(w => w.Bounds.Y + w.Bounds.Height);
        return new Rect2d(x1, y1, x2 - x1, y2 - y1);
    }

    // ------------------------------------------------------------------ keycap templates

    private IReadOnlyList<(string, Mat)> LoadKeyTemplates()
    {
        var folder = _profile.ResolvePath(_profile.Hints.KeyTemplatesFolder);
        if (folder is null || !Directory.Exists(folder))
            return [];
        var list = new List<(string, Mat)>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.png"))
        {
            try
            {
                var img = Cv2.ImDecode(File.ReadAllBytes(file), ImreadModes.Grayscale);
                if (img.Empty())
                {
                    img.Dispose();
                    continue;
                }

                list.Add((Path.GetFileNameWithoutExtension(file), img));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cannot load key template {File}", file);
            }
        }

        if (list.Count > 0)
            _logger.LogInformation("Loaded {Count} keycap templates from {Folder}", list.Count, folder);
        return list;
    }

    /// <param name="image">Gray image scaled to <paramref name="pxPerRef"/> pixels per reference pixel.</param>
    private IReadOnlyList<OcrWord> MatchKeycaps(Mat image, double pxPerRef)
    {
        var templates = _keyTemplates.Value;
        if (templates.Count == 0)
            return [];
        var hits = new List<(double Score, OcrWord Word)>();
        foreach (var (name, template) in templates)
        {
            using var t = new Mat();
            Cv2.Resize(template, t, new Size(), pxPerRef, pxPerRef, pxPerRef >= 1 ? InterpolationFlags.Cubic : InterpolationFlags.Area);
            if (t.Width >= image.Width || t.Height >= image.Height || t.Width < 4 || t.Height < 4)
                continue;
            using var res = new Mat();
            Cv2.MatchTemplate(image, t, res, TemplateMatchModes.CCoeffNormed);
            while (true)
            {
                Cv2.MinMaxLoc(res, out _, out var max, out _, out var loc);
                if (max < _profile.Hints.KeyTemplateThreshold)
                    break;
                hits.Add((max, new OcrWord($"[{name}]", new Rect2d(loc.X, loc.Y, t.Width, t.Height))));
                // Suppress this neighbourhood.
                var sup = UiScaler.Clamp(new Rect(loc.X - t.Width / 2, loc.Y - t.Height / 2, t.Width, t.Height), res.Width, res.Height);
                res[sup].SetTo(Scalar.All(-1));
                if (hits.Count > 64)
                    break;
            }
        }

        // Non-maximum suppression across templates.
        var kept = new List<OcrWord>();
        foreach (var (_, word) in hits.OrderByDescending(h => h.Score))
        {
            if (!kept.Any(k => Overlaps(k.Bounds, word.Bounds)))
                kept.Add(word);
        }

        return kept;
    }
}
