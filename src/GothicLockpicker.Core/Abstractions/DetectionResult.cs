namespace GothicLockpicker.Core.Abstractions;

/// <summary>
/// Result of reading the lockpicking minigame from one captured frame.
/// Plate indexing convention: index 0 = BOTTOM plate on screen ("Plate 1" in guides), increasing upwards.
/// Positions are 0..6 (left to right), 3 = center/target.
/// </summary>
public sealed record DetectionResult
{
    public required bool MinigameVisible { get; init; }
    /// <summary>Pin position per plate (index 0 = bottom). Empty when not visible.</summary>
    public IReadOnlyList<int> Positions { get; init; } = Array.Empty<int>();
    /// <summary>Currently highlighted plate index, or -1 if unknown.</summary>
    public int SelectedPlate { get; init; } = -1;
    /// <summary>True when the game shows the lock as opened (all pins up / success state).</summary>
    public bool Solved { get; init; }
    /// <summary>0..1 overall confidence of this reading.</summary>
    public double Confidence { get; init; }
    /// <summary>Lockpick count shown in the minigame UI (badge on the lockpick icon), or null if not read.
    /// A decrease during a session means a pick broke.</summary>
    public int? LockpicksRemaining { get; init; }
    /// <summary>Frame size the result refers to.</summary>
    public int FrameWidth { get; init; }
    public int FrameHeight { get; init; }
    /// <summary>Optional geometry for the debug overlay.</summary>
    public PixelRect? PanelBounds { get; init; }
    public IReadOnlyList<PlateGeometry>? Plates { get; init; }
    /// <summary>Optional human-readable diagnostics (why detection failed, etc.).</summary>
    public string? Diagnostics { get; init; }

    public int PlateCount => Positions.Count;

    public static DetectionResult NotVisible(string? diagnostics = null) =>
        new() { MinigameVisible = false, Diagnostics = diagnostics };

    /// <summary>Same visible state (positions, selection, solved) - used for stability checks.</summary>
    public bool SameStateAs(DetectionResult? other) =>
        other is not null
        && MinigameVisible == other.MinigameVisible
        && Solved == other.Solved
        && SelectedPlate == other.SelectedPlate
        && Positions.SequenceEqual(other.Positions);
}
