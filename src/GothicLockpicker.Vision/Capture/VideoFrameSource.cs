using OpenCvSharp;

namespace GothicLockpicker.Vision.Capture;

/// <summary>Frames from a video file via OpenCV VideoCapture (FFmpeg backend). Returns null at the end of the video.</summary>
public sealed class VideoFrameSource : IFrameSource
{
    private readonly object _gate = new();
    private readonly VideoCapture _capture;
    private bool _disposed;

    public VideoFrameSource(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Video file not found.", path);
        _capture = new VideoCapture(path);
        if (!_capture.IsOpened())
        {
            _capture.Dispose();
            throw new InvalidOperationException($"Cannot open video '{path}'.");
        }

        Name = $"video:{path}";
    }

    public string Name { get; }

    public double Fps => _capture.Fps > 0 ? _capture.Fps : 30;
    public int FrameCount => (int)_capture.FrameCount;

    /// <summary>Position of the next frame, in milliseconds.</summary>
    public double PositionMs
    {
        get { lock (_gate) return _capture.PosMsec; }
        set { lock (_gate) _capture.PosMsec = (int)Math.Round(value); }
    }

    public CapturedFrame? TryCapture()
    {
        lock (_gate)
        {
            if (_disposed)
                return null;
            var mat = new Mat();
            try
            {
                var posMs = _capture.PosMsec;
                if (!_capture.Read(mat) || mat.Empty())
                {
                    mat.Dispose();
                    return null;
                }

                if (mat.Channels() == 4)
                    Cv2.CvtColor(mat, mat, ColorConversionCodes.BGRA2BGR);
                else if (mat.Channels() == 1)
                    Cv2.CvtColor(mat, mat, ColorConversionCodes.GRAY2BGR);
                return new CapturedFrame(mat, DateTimeOffset.UnixEpoch.AddMilliseconds(posMs));
            }
            catch (Exception)
            {
                mat.Dispose();
                return null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _capture.Dispose();
        }
    }
}
