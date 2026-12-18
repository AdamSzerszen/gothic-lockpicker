using OpenCvSharp;

namespace GothicLockpicker.Vision.Capture;

/// <summary>
/// A frame source fed from memory (tests, Lab, replay). Returns a clone of the current frame; if a queue of
/// frames is enqueued, each capture dequeues one and the last dequeued frame becomes the current one.
/// </summary>
public sealed class InMemoryFrameSource : IFrameSource
{
    private readonly object _gate = new();
    private readonly Queue<Mat> _queue = new();
    private Mat? _current;

    public InMemoryFrameSource(Mat? initial = null)
    {
        if (initial is not null)
            _current = initial.Clone();
    }

    public string Name => "memory";

    /// <summary>Number of captures served so far.</summary>
    public int CaptureCount { get; private set; }

    /// <summary>Replaces the current frame (a clone is stored); null = no frame available.</summary>
    public void SetFrame(Mat? frame)
    {
        lock (_gate)
        {
            _current?.Dispose();
            _current = frame?.Clone();
        }
    }

    /// <summary>Enqueues a frame (cloned) to be served by a future capture.</summary>
    public void Enqueue(Mat frame)
    {
        lock (_gate)
            _queue.Enqueue(frame.Clone());
    }

    public CapturedFrame? TryCapture()
    {
        lock (_gate)
        {
            CaptureCount++;
            if (_queue.Count > 0)
            {
                _current?.Dispose();
                _current = _queue.Dequeue();
            }

            return _current is null ? null : new CapturedFrame(_current.Clone(), DateTimeOffset.Now);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _current?.Dispose();
            _current = null;
            while (_queue.Count > 0)
                _queue.Dequeue().Dispose();
        }
    }
}
