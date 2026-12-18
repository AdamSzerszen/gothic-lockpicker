using GothicLockpicker.Core.Abstractions;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Detection;

internal static class DetectionGeometry
{
    /// <summary>Maps a result computed on the content view back to full-frame coordinates.</summary>
    public static DetectionResult ToFullFrame(this DetectionResult r, Rect content, int fullWidth, int fullHeight)
    {
        PixelRect Move(PixelRect p) => new(p.X + content.X, p.Y + content.Y, p.Width, p.Height);
        return r with
        {
            FrameWidth = fullWidth,
            FrameHeight = fullHeight,
            PanelBounds = r.PanelBounds is { } pb ? Move(pb) : null,
            Plates = r.Plates?.Select(pl => new PlateGeometry(Move(pl.Bounds), pl.Holes.Select(Move).ToList())).ToList(),
        };
    }
}
