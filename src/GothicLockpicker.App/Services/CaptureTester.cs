using System.Windows.Media.Imaging;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision;
using GothicLockpicker.Vision.Detection;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace GothicLockpicker.App.Services;

/// <summary>Result of the "Test capture" button.</summary>
public sealed record CaptureTestResult(DetectionResult Detection, BitmapSource? Thumbnail, int FrameWidth, int FrameHeight);

/// <summary>Grabs one frame of the game window, runs the detector and renders a thumbnail with the detection overlay.</summary>
public sealed class CaptureTester(StableReader reader, ILogger<CaptureTester> logger)
{
    private const int ThumbnailWidth = 960;

    public async Task<CaptureTestResult> RunAsync(CancellationToken ct = default)
    {
        var detection = await reader.ReadOnceAsync(ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            using var frame = reader.GetLastFrameCopy();
            if (frame is null || frame.Empty())
            {
                logger.LogInformation("Test capture: no frame (game window not found or not capturable).");
                return new CaptureTestResult(detection, null, 0, 0);
            }

            DetectionOverlay.Draw(frame, detection);
            using var thumb = new Mat();
            var scale = Math.Min(1.0, ThumbnailWidth / (double)frame.Width);
            Cv2.Resize(frame, thumb, new OpenCvSharp.Size(Math.Max(1, (int)(frame.Width * scale)), Math.Max(1, (int)(frame.Height * scale))),
                interpolation: InterpolationFlags.Area);
            Cv2.ImEncode(".png", thumb, out var png);

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(png);
            image.EndInit();
            image.Freeze();
            logger.LogInformation("Test capture: {Width}x{Height}, visible={Visible}, plates={Plates}, positions=[{Positions}], selected={Selected}, picks={Picks}. {Diag}",
                frame.Width, frame.Height, detection.MinigameVisible, detection.PlateCount, string.Join(",", detection.Positions),
                detection.SelectedPlate, detection.LockpicksRemaining, detection.Diagnostics);
            return new CaptureTestResult(detection, image, frame.Width, frame.Height);
        }, ct).ConfigureAwait(false);
    }
}
