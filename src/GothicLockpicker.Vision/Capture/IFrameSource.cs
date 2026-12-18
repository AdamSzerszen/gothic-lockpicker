using OpenCvSharp;

namespace GothicLockpicker.Vision.Capture;

/// <summary>One captured frame: a BGR 8UC3 image (owned by this object) and its capture time.</summary>
public sealed class CapturedFrame : IDisposable
{
    public CapturedFrame(Mat image, DateTimeOffset timestamp)
    {
        Image = image;
        Timestamp = timestamp;
    }

    /// <summary>BGR, CV_8UC3. Disposed together with this frame.</summary>
    public Mat Image { get; }
    public DateTimeOffset Timestamp { get; }
    public int Width => Image.Width;
    public int Height => Image.Height;

    public void Dispose() => Image.Dispose();
}

/// <summary>A source of frames (game window, files, video, memory). Implementations are thread-safe.</summary>
public interface IFrameSource : IDisposable
{
    /// <summary>Short description for logs.</summary>
    string Name { get; }

    /// <summary>
    /// Returns the most recent frame (caller owns and must dispose it), or null when no frame is available
    /// (window not found / minimized / closed, end of video...). Should not throw for expected conditions.
    /// </summary>
    CapturedFrame? TryCapture();
}
