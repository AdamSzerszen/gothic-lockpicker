using System.Globalization;
using GothicLockpicker.Core.Abstractions;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Detection;

/// <summary>Draws a <see cref="DetectionResult"/> onto a BGR frame (debug images, Lab tool).</summary>
public static class DetectionOverlay
{
    public static void Draw(Mat bgr, DetectionResult r)
    {
        var thick = Math.Max(1, bgr.Height / 540);
        var font = Math.Max(0.4, bgr.Height / 1800.0);
        if (r.PanelBounds is { } pb)
            Cv2.Rectangle(bgr, ToRect(pb), new Scalar(255, 255, 0), thick);

        if (r.Plates is { } plates)
        {
            for (var i = 0; i < plates.Count; i++)
            {
                var plate = plates[i];
                var selected = i == r.SelectedPlate;
                if (selected || plate.Holes.Count == 0)
                    Cv2.Rectangle(bgr, ToRect(plate.Bounds), selected ? new Scalar(255, 0, 255) : new Scalar(0, 255, 0), selected ? thick * 2 : thick);
                var pos = i < r.Positions.Count ? r.Positions[i] : -1;
                for (var h = 0; h < plate.Holes.Count; h++)
                {
                    var hr = ToRect(plate.Holes[h]);
                    var color = h == pos ? new Scalar(0, 0, 255) : h == LockConstants.Center ? new Scalar(0, 255, 255) : new Scalar(0, 200, 0);
                    Cv2.Rectangle(bgr, hr, color, h == pos ? thick * 2 : thick);
                }

                var label = $"#{i}:{pos}";
                // Label next to the pin's hole when known (bars of the 3D lock overlap), else right of the plate.
                var at = pos >= 0 && pos < plate.Holes.Count
                    ? new Point(plate.Holes[pos].X - 14 * thick * (int)Math.Ceiling(font * 2), plate.Holes[pos].Y - 2 * thick)
                    : new Point(plate.Bounds.Right + 6 * thick, plate.Bounds.Y + plate.Bounds.Height / 2 + 5 * thick);
                DrawLabel(bgr, label, at, font * 0.8, Math.Max(1, thick / 2));
            }
        }

        var summary = r.MinigameVisible
            ? string.Create(CultureInfo.InvariantCulture, $"VISIBLE plates={r.PlateCount} pos=[{string.Join(",", r.Positions)}] sel={r.SelectedPlate} solved={r.Solved} picks={r.LockpicksRemaining?.ToString(CultureInfo.InvariantCulture) ?? "?"} conf={r.Confidence:0.00}")
            : "NOT VISIBLE";
        DrawLabel(bgr, summary, new Point(10, (int)(30 * font * 2)), font * 1.2, thick);
        if (!string.IsNullOrEmpty(r.Diagnostics))
        {
            var text = r.Diagnostics.Length > 160 ? r.Diagnostics[..160] + "..." : r.Diagnostics;
            DrawLabel(bgr, text, new Point(10, (int)(30 * font * 4)), font * 0.8, Math.Max(1, thick / 2));
        }
    }

    private static void DrawLabel(Mat bgr, string text, Point at, double scale, int thick)
    {
        Cv2.PutText(bgr, text, at, HersheyFonts.HersheySimplex, scale, new Scalar(0, 0, 0), thick + 2, LineTypes.AntiAlias);
        Cv2.PutText(bgr, text, at, HersheyFonts.HersheySimplex, scale, new Scalar(255, 255, 255), thick, LineTypes.AntiAlias);
    }

    private static Rect ToRect(PixelRect r) => new(r.X, r.Y, r.Width, r.Height);
}
