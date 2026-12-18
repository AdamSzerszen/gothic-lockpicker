namespace GothicLockpicker.Core.Abstractions;

/// <summary>Axis-aligned rectangle in captured-frame pixel coordinates (client area of the game window).</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>Detected geometry of one plate, used by the debug overlay.</summary>
/// <param name="Bounds">Whole plate row.</param>
/// <param name="Holes">Exactly <see cref="LockConstants.HoleCount"/> hole rectangles, left to right.</param>
public sealed record PlateGeometry(PixelRect Bounds, IReadOnlyList<PixelRect> Holes);
