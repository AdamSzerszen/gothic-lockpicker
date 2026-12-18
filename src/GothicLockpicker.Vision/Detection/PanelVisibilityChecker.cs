using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Profile;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Detection;

/// <summary>Score of one UI anchor in a frame.</summary>
/// <param name="Contrast">Std-dev of the matched region relative to the template (≈1 normally, lower while fading).</param>
public sealed record AnchorScore(string Name, double Score, double Threshold, bool Matched, double Contrast = 1.0);

/// <summary>
/// Cheap visibility check based on fixed 2D UI elements of the lockpicking screen (title ornament, lockpick icon,
/// ESC keycap...): each anchor's ROI is cropped, normalised to reference scale and matched with its template
/// (TM_CCOEFF_NORMED). Visible when at least <see cref="VisibilitySettings.MinAnchors"/> anchors match.
/// Usable by any <see cref="ILockDetector"/>. Thread-safe; never throws.
/// </summary>
public sealed class PanelVisibilityChecker
{
    private readonly VisionProfile _profile;
    private readonly ILogger _logger;
    private readonly Lazy<IReadOnlyList<(UiAnchor Anchor, Mat? Template)>> _anchors;

    public PanelVisibilityChecker(VisionProfile profile, ILogger? logger = null)
    {
        _profile = profile;
        _logger = logger ?? NullLogger.Instance;
        _anchors = new Lazy<IReadOnlyList<(UiAnchor, Mat?)>>(LoadAnchors);
        _content = new ContentRectDetector(profile.Content);
    }

    private readonly ContentRectDetector _content;

    /// <summary>Number of anchors whose template could be loaded.</summary>
    public int LoadedAnchorCount => _anchors.Value.Count(a => a.Template is not null);

    /// <summary>True when enough anchors match. False when no anchor template is available. Black bars are ignored.</summary>
    public bool IsVisible(Mat? bgr) => Evaluate(Score(bgr));

    /// <summary>Like <see cref="IsVisible"/> for a frame already cropped to the video content.</summary>
    internal bool IsVisibleContent(Mat content) => Evaluate(ScoreContent(content));

    private bool Evaluate(IReadOnlyList<AnchorScore> scores)
    {
        var loaded = LoadedAnchorCount;
        if (loaded == 0)
            return false;
        var needed = Math.Clamp(_profile.Visibility.MinAnchors, 1, loaded);
        return scores.Count(s => s.Matched) >= needed;
    }

    /// <summary>Per-anchor scores (diagnostics / tuning). Black bars around the video content are ignored.</summary>
    public IReadOnlyList<AnchorScore> Score(Mat? bgr)
    {
        if (bgr is null || bgr.IsDisposed || bgr.Empty() || bgr.Depth() != MatType.CV_8U)
            return [];
        try
        {
            var rect = _content.Get(bgr);
            using var view = new Mat(bgr, rect);
            return ScoreContent(view);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Anchor matching failed");
            return [];
        }
    }

    /// <summary>Per-anchor scores of a frame already cropped to the video content.</summary>
    internal IReadOnlyList<AnchorScore> ScoreContent(Mat bgr)
    {
        var result = new List<AnchorScore>();
        if (bgr.Empty() || bgr.Depth() != MatType.CV_8U)
            return result;
        try
        {
            var scaler = UiScaler.For(bgr.Width, bgr.Height, _profile);
            foreach (var (anchor, template) in _anchors.Value)
            {
                if (template is null)
                    continue;
                var (score, contrast) = MatchAnchor(bgr, scaler, anchor, template);
                var matched = score >= anchor.Threshold && contrast >= _profile.Visibility.MinContrast;
                result.Add(new AnchorScore(anchor.Name, score, anchor.Threshold, matched, contrast));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Anchor matching failed");
        }

        return result;
    }

    private static (double Score, double Contrast) MatchAnchor(Mat bgr, UiScaler scaler, UiAnchor anchor, Mat template)
    {
        var roi = scaler.MapRect(anchor.Roi);
        if (roi.Width < 4 || roi.Height < 4)
            return (0, 0);
        using var crop = new Mat(bgr, roi);
        using var gray = new Mat();
        switch (crop.Channels())
        {
            case 3:
                Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
                break;
            case 4:
                Cv2.CvtColor(crop, gray, ColorConversionCodes.BGRA2GRAY);
                break;
            default:
                crop.CopyTo(gray);
                break;
        }

        // Templates are cut at reference scale: bring the ROI to reference scale.
        var toRef = 1.0 / scaler.Scale;
        using var scaled = new Mat();
        Cv2.Resize(gray, scaled, new Size(), toRef, toRef, toRef < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
        if (scaled.Width < template.Width || scaled.Height < template.Height)
            return (0, 0);
        using var res = new Mat();
        Cv2.MatchTemplate(scaled, template, res, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(res, out _, out var max, out _, out var loc);
        if (!double.IsFinite(max))
            return (0, 0);

        // Normalised correlation ignores brightness scaling, so compare contrast explicitly (fade in / out).
        using var patch = new Mat(scaled, new Rect(loc.X, loc.Y, template.Width, template.Height));
        Cv2.MeanStdDev(patch, out _, out var patchStd);
        Cv2.MeanStdDev(template, out _, out var templateStd);
        var contrast = templateStd.Val0 > 1e-6 ? patchStd.Val0 / templateStd.Val0 : 0;
        return (max, contrast);
    }

    private IReadOnlyList<(UiAnchor, Mat?)> LoadAnchors()
    {
        var list = new List<(UiAnchor, Mat?)>();
        foreach (var a in _profile.Visibility.Anchors ?? [])
        {
            Mat? t = null;
            var path = _profile.ResolvePath(a.TemplateFile);
            try
            {
                if (path is not null && File.Exists(path))
                {
                    t = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
                    if (t.Empty())
                    {
                        t.Dispose();
                        t = null;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cannot load anchor template {Path}", path);
                t = null;
            }

            if (t is null)
                _logger.LogWarning("Visibility anchor '{Name}' has no template ({Path})", a.Name, path);
            list.Add((a, t));
        }

        return list;
    }
}
