using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Profile;
using OpenCvSharp;

namespace GothicLockpicker.Vision.Detection;

/// <summary>
/// Reads the lock state from one frame. Implementations must be thread-safe and must never throw for bad input
/// (return <see cref="DetectionResult.NotVisible"/> with diagnostics instead).
/// </summary>
public interface ILockDetector
{
    VisionProfile Profile { get; }

    /// <summary>Full detection (positions, selection, solved). <paramref name="frame"/> is BGR (gray/BGRA accepted).</summary>
    DetectionResult Detect(Mat? frame);

    /// <summary>Cheap check whether the lockpicking screen is shown (watcher; a few ms).</summary>
    bool IsPanelVisible(Mat? frame);
}
