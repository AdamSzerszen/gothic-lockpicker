using System.Diagnostics;
using GothicLockpicker.Vision.Profile;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Capture;

/// <summary>
/// Finds the rectangle of the actual video content inside a captured frame. Streaming clients (GeForce NOW in a window)
/// letterbox / pillarbox the 16:9 stream inside the client area with black bars; all UI geometry must be computed
/// relative to the content, not the client area.
/// <para>
/// Method: per-column and per-row maximum brightness (downscaled, blurred) → first/last non-black column/row.
/// A dark scene can look like a bar, so dark edges alone prove nothing: real bars are equally wide on both sides and leave a
/// rectangle of a usual stream aspect. The result is the centred rectangle of the expected aspect (16:9) when everything
/// outside it is black, else a letterboxed rectangle of another common aspect, else the full frame.
/// Results are cached per frame size and re-detected every <see cref="ContentRectSettings.RedetectSeconds"/>.
/// </para>
/// Thread-safe; never throws.
/// </summary>
public sealed class ContentRectDetector
{
    private readonly ContentRectSettings _settings;
    private readonly object _gate = new();
    private Size _cachedSize;
    private Rect _cachedRect;
    private long _cachedAt;
    private bool _hasCache;

    public ContentRectDetector(ContentRectSettings? settings = null)
    {
        _settings = settings ?? new ContentRectSettings();
    }

    /// <summary>Content rectangle for <paramref name="frame"/> (cached), or the full frame.</summary>
    public Rect Get(Mat frame)
    {
        var full = new Rect(0, 0, frame.Width, frame.Height);
        if (!_settings.Enabled || frame.Empty())
            return full;
        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (_hasCache && _cachedSize == frame.Size()
                && Stopwatch.GetElapsedTime(_cachedAt, now).TotalSeconds < _settings.RedetectSeconds)
                return _cachedRect;
        }

        var detected = Detect(frame, _settings, out var reliable);
        lock (_gate)
        {
            if (reliable)
            {
                _cachedSize = frame.Size();
                _cachedRect = detected;
                _cachedAt = now;
                _hasCache = true;
            }
            else if (_hasCache && _cachedSize == frame.Size())
            {
                // e.g. a black loading frame: keep the last known content rectangle.
                return _cachedRect;
            }
        }

        return detected;
    }

    /// <summary>Usual stream aspects besides the expected one: 5:4, 4:3, 16:10, 21:9 (three variants), 32:9.</summary>
    private static readonly double[] CommonAspects = [5 / 4.0, 4 / 3.0, 16 / 10.0, 64 / 27.0, 43 / 18.0, 21 / 9.0, 32 / 9.0];

    /// <summary>The largest centred rectangle of the given aspect (0 = the full frame).</summary>
    private static Rect Centered(Size frame, double aspect)
    {
        if (aspect <= 0)
            return new Rect(0, 0, frame.Width, frame.Height);
        if (frame.Width / (double)frame.Height > aspect)
        {
            var width = (int)Math.Round(frame.Height * aspect);
            return new Rect((frame.Width - width) / 2, 0, width, frame.Height);
        }

        var height = (int)Math.Round(frame.Width / aspect);
        return new Rect(0, (frame.Height - height) / 2, frame.Width, height);
    }

    /// <summary>Both margins (without the blurred pixel next to the content) are black, not just dark.</summary>
    private static bool IsPureBlack(Mat profile, int margin)
    {
        const int pureBlack = 2;
        var n = (int)profile.Total();
        byte At(int i) => profile.Rows == 1 ? profile.At<byte>(0, i) : profile.At<byte>(i, 0);
        for (var i = 0; i < margin - 1; i++)
        {
            if (At(i) > pureBlack || At(n - 1 - i) > pureBlack)
                return false;
        }

        return true;
    }

    /// <summary>Forget the cached rectangle.</summary>
    public void Reset()
    {
        lock (_gate)
            _hasCache = false;
    }

    /// <summary>Stateless detection. <paramref name="reliable"/> is false for (almost) black frames.</summary>
    public static Rect Detect(Mat frame, ContentRectSettings settings, out bool reliable)
    {
        reliable = false;
        var full = new Rect(0, 0, frame.Width, frame.Height);
        try
        {
            if (frame.Empty() || frame.Width < 32 || frame.Height < 32)
                return full;

            // Work on a small gray copy (bars are uniform, precision of ~1 small pixel is enough before snapping).
            var f = Math.Min(1.0, 480.0 / frame.Width);
            using var small = new Mat();
            Cv2.Resize(frame, small, new Size(), f, f, InterpolationFlags.Area);
            using var gray = new Mat();
            switch (small.Channels())
            {
                case 3:
                    Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
                    break;
                case 4:
                    Cv2.CvtColor(small, gray, ColorConversionCodes.BGRA2GRAY);
                    break;
                default:
                    small.CopyTo(gray);
                    break;
            }

            Cv2.GaussianBlur(gray, gray, new Size(3, 3), 0);
            using var colMax = new Mat();
            using var rowMax = new Mat();
            Cv2.Reduce(gray, colMax, ReduceDimension.Row, ReduceTypes.Max, MatType.CV_8U);
            Cv2.Reduce(gray, rowMax, ReduceDimension.Column, ReduceTypes.Max, MatType.CV_8U);
            var w = gray.Width;
            var h = gray.Height;
            var t = settings.BlackThreshold;
            int left = 0, right = w - 1, top = 0, bottom = h - 1;
            while (left < w && colMax.At<byte>(0, left) <= t)
                left++;
            while (right > left && colMax.At<byte>(0, right) <= t)
                right--;
            while (top < h && rowMax.At<byte>(top, 0) <= t)
                top++;
            while (bottom > top && rowMax.At<byte>(bottom, 0) <= t)
                bottom--;
            if (left >= w || top >= h)
                return full; // black frame: unreliable

            reliable = true;
            // Streaming clients centre the video: only a margin present on BOTH sides can be a bar.
            var marginX = Math.Min(left, w - 1 - right);
            var marginY = Math.Min(top, h - 1 - bottom);
            const int minBar = 2; // small pixels
            if (marginX < minBar && marginY < minBar)
                return full;

            var detected = UiScaler.Clamp(new Rect(
                (int)Math.Floor(marginX / f),
                (int)Math.Floor(marginY / f),
                (int)Math.Ceiling((w - 2 * marginX) / f),
                (int)Math.Ceiling((h - 2 * marginY) / f)), frame.Width, frame.Height);

            var snap = Centered(full.Size, settings.ExpectedAspect);
            // Content can be dark, never wider than its rectangle: every detected edge must lie on or inside the snapped one.
            var insideSnap = detected.Width <= snap.Width + 2 * settings.SnapTolerance * frame.Width
                             && detected.Height <= snap.Height + 2 * settings.SnapTolerance * frame.Height;
            var closeToSnap = insideSnap
                              && detected.Width >= snap.Width * (1 - 4 * settings.SnapTolerance)
                              && detected.Height >= snap.Height * (1 - 4 * settings.SnapTolerance);
            if (closeToSnap)
                return snap;

            // A stream of another common aspect: truly black bars on one axis only (a dark scene is not perfectly black).
            if (marginX < minBar != marginY < minBar && IsPureBlack(marginX >= minBar ? colMax : rowMax, Math.Max(marginX, marginY)))
            {
                var aspect = detected.Width / (double)Math.Max(1, detected.Height);
                foreach (var known in CommonAspects)
                {
                    if (Math.Abs(aspect / known - 1) <= 0.012)
                        return Centered(full.Size, known);
                }
            }

            return insideSnap ? snap : full;
        }
        catch (Exception)
        {
            return full;
        }
    }
}
