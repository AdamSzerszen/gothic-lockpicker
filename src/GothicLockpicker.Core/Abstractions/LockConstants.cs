namespace GothicLockpicker.Core.Abstractions;

public static class LockConstants
{
    /// <summary>Holes per plate. Positions are 0..HoleCount-1, left to right.</summary>
    public const int HoleCount = 7;
    /// <summary>Target (center) position, 0-based.</summary>
    public const int Center = 3;
    public const int MinPlates = 1;
    /// <summary>Guides report 4-7 plates; solver supports up to this many.</summary>
    public const int MaxPlates = 8;
}
