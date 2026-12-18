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
/// If bars were found and the result is close to the centred rectangle of the expected aspect (16:9), it snaps to
/// that exact rectangle. A frame without bars, an implausible result or an (almost) black frame gives the full frame.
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
            var minBar = 2; // small pixels
            var hasBars = left >= minBar || top >= minBar || w - 1 - right >= minBar || h - 1 - bottom >= minBar;
            if (!hasBars)
                return full;

            var detected = new Rect(
                (int)Math.Floor(left / f),
                (int)Math.Floor(top / f),
                (int)Math.Ceiling((right - left + 1) / f),
                (int)Math.Ceiling((bottom - top + 1) / f));
            detected = UiScaler.Clamp(detected, frame.Width, frame.Height);

            // Snap to the centred rectangle of the expected aspect if the detection is close to it (dark content near
            // an edge can make the detected rectangle slightly smaller).
            var aspect = settings.ExpectedAspect;
            if (aspect > 0)
            {
                Rect snap;
                if (frame.Width / (double)frame.Height > aspect)
                {
                    var cw = (int)Math.Round(frame.Height * aspect);
                    snap = new Rect((frame.Width - cw) / 2, 0, cw, frame.Height);
                }
                else
                {
                    var ch = (int)Math.Round(frame.Width / aspect);
                    snap = new Rect(0, (frame.Height - ch) / 2, frame.Width, ch);
                }

                var tolX = settings.SnapTolerance * frame.Width;
                var tolY = settings.SnapTolerance * frame.Height;
                // Every detected edge must lie on or inside the snapped one (content can be dark, never wider).
                if (detected.X >= snap.X - tolX && detected.Right <= snap.Right + tolX
                    && detected.Y >= snap.Y - tolY && detected.Bottom <= snap.Bottom + tolY
                    && detected.Width >= snap.Width * (1 - 4 * settings.SnapTolerance)
                    && detected.Height >= snap.Height * (1 - 4 * settings.SnapTolerance))
                    return snap;
            }

            // Not the expected aspect: accept a plausible detection, otherwise use the full frame.
            var a = detected.Width / (double)Math.Max(1, detected.Height);
            var area = detected.Width * (double)detected.Height / (frame.Width * (double)frame.Height);
            if (a < 1.0 || a > 2.6 || area < 0.4)
                return full;
            return detected;
        }
        catch (Exception)
        {
            return full;
        }
    }
}
