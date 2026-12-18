using GothicLockpicker.Core.Abstractions;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Profile;

/// <summary>
/// Maps reference-resolution coordinates (e.g. 1920x1080) to frame pixels the way UE UMG does:
/// uniform scale = frameHeight / referenceHeight (times an optional search factor), with anchoring
/// so that e.g. a horizontally centered panel stays centered on 21:9 or 4:3 frames.
/// </summary>
public readonly record struct UiScaler(int FrameWidth, int FrameHeight, double RefWidth, double RefHeight, double Factor = 1.0)
{
    public static UiScaler For(int frameWidth, int frameHeight, VisionProfile profile, double factor = 1.0) =>
        new(frameWidth, frameHeight, profile.ReferenceWidth, profile.ReferenceHeight, factor);

    /// <summary>Frame pixels per reference pixel.</summary>
    public double Scale => FrameHeight / RefHeight * Factor;

    public double MapX(double refX, HorizontalAnchor anchor) => anchor switch
    {
        HorizontalAnchor.Left => refX * Scale,
        HorizontalAnchor.Right => FrameWidth - (RefWidth - refX) * Scale,
        _ => FrameWidth / 2.0 + (refX - RefWidth / 2.0) * Scale,
    };

    public double MapY(double refY, VerticalAnchor anchor) => anchor switch
    {
        VerticalAnchor.Top => refY * Scale,
        VerticalAnchor.Bottom => FrameHeight - (RefHeight - refY) * Scale,
        _ => FrameHeight / 2.0 + (refY - RefHeight / 2.0) * Scale,
    };

    /// <summary>Maps a reference rect to frame pixels (not clamped).</summary>
    public Rect MapRectUnclamped(RefRect r)
    {
        var x = MapX(r.X, r.HAnchor);
        var y = MapY(r.Y, r.VAnchor);
        return new Rect((int)Math.Round(x), (int)Math.Round(y),
            (int)Math.Round(r.Width * Scale), (int)Math.Round(r.Height * Scale));
    }

    /// <summary>Maps a reference rect to frame pixels, clamped to the frame (may be empty).</summary>
    public Rect MapRect(RefRect r) => Clamp(MapRectUnclamped(r), FrameWidth, FrameHeight);

    public static Rect Clamp(Rect r, int width, int height)
    {
        var x1 = Math.Clamp(r.X, 0, width);
        var y1 = Math.Clamp(r.Y, 0, height);
        var x2 = Math.Clamp(r.X + r.Width, 0, width);
        var y2 = Math.Clamp(r.Y + r.Height, 0, height);
        return new Rect(x1, y1, Math.Max(0, x2 - x1), Math.Max(0, y2 - y1));
    }

    public static PixelRect ToPixelRect(Rect r) => new(r.X, r.Y, r.Width, r.Height);
}
