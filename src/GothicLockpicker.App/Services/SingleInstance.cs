namespace GothicLockpicker.App.Services;

/// <summary>
/// Single-instance guard (named mutex). A second instance signals the first one (named event) to show its window
/// and exits.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\GothicLockpicker.SingleInstance";
    private const string EventName = @"Local\GothicLockpicker.Activate";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle? _activate;
    private readonly RegisteredWaitHandle? _registration;

    private SingleInstance(Mutex mutex, EventWaitHandle activate, Action onActivate)
    {
        _mutex = mutex;
        _activate = activate;
        _registration = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => onActivate(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>
    /// Returns the guard for the first instance, or null when another instance already runs (it has been asked to
    /// show its window).
    /// </summary>
    /// <param name="onActivate">Called on a thread-pool thread when another instance asks this one to activate.</param>
    public static SingleInstance? TryAcquire(Action onActivate)
    {
        var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            try
            {
                using var existing = EventWaitHandle.OpenExisting(EventName);
                existing.Set();
            }
            catch (Exception)
            {
                // The first instance is starting up or shutting down; nothing to activate.
            }
            return null;
        }

        var activate = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
        return new SingleInstance(mutex, activate, onActivate);
    }

    public void Dispose()
    {
        _registration?.Unregister(null);
        _activate?.Dispose();
        try { _mutex.ReleaseMutex(); }
        catch (ApplicationException) { }
        _mutex.Dispose();
    }
}
