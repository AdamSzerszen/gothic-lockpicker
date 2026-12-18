using System.Collections.Concurrent;
using System.ComponentModel;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input.Native;
using Microsoft.Extensions.Logging;

namespace GothicLockpicker.Input;

/// <summary>
/// System-wide hotkeys via RegisterHotKey on a dedicated background thread with its own Win32 message loop
/// (thread-level registration, hWnd = NULL, so WM_HOTKEY lands in that thread's queue). All registrations
/// run on that thread; public methods are thread-safe and block until the operation completed.
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    private const uint WM_INVOKE = NativeMethods.WM_APP + 0x47; // custom: "run queued work items"
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(5);

    private readonly SynchronizationContext? _eventContext;
    private readonly ILogger? _logger;
    private readonly Thread _thread;
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly ManualResetEventSlim _ready = new(false);

    // Owned by the hotkey thread only.
    private readonly Dictionary<string, (int Id, HotkeyBinding Binding)> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _byId = new();
    private int _nextId = 1;

    private uint _threadId;
    private Exception? _startupError;
    private volatile bool _disposed;

    /// <param name="eventContext">
    /// If set (e.g. <c>SynchronizationContext.Current</c> on the WPF UI thread), <see cref="HotkeyPressed"/> is
    /// posted to it; otherwise it is raised on the internal hotkey thread.
    /// </param>
    public GlobalHotkeyManager(SynchronizationContext? eventContext = null, ILogger? logger = null)
    {
        _eventContext = eventContext;
        _logger = logger;
        _thread = new Thread(MessageLoop)
        {
            IsBackground = true,
            Name = "GothicLockpicker.GlobalHotkeys",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();

        if (!_ready.Wait(OperationTimeout))
            throw new InvalidOperationException("The global hotkey thread did not start.");
        if (_startupError is not null)
            throw new InvalidOperationException("The global hotkey thread failed to start.", _startupError);
    }

    /// <summary>Raised with the registration name when a hotkey is pressed (see constructor for the thread).</summary>
    public event EventHandler<string>? HotkeyPressed;

    /// <summary>Names currently registered.</summary>
    public IReadOnlyCollection<string> RegisteredNames => Invoke(() => _byName.Keys.ToArray());

    /// <summary>
    /// Registers (or re-registers) the hotkey <paramref name="name"/>. On failure <paramref name="error"/> describes
    /// why (e.g. the combination is already used by another application) and the previous binding of this name,
    /// if any, stays active.
    /// </summary>
    public bool TryRegister(string name, HotkeyBinding binding, out string? error)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(binding);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var (ok, err) = Invoke(() => RegisterCore(name, binding));
        error = err;
        return ok;
    }

    /// <summary>Removes the hotkey <paramref name="name"/> (no-op if not registered).</summary>
    public void Unregister(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (_disposed)
            return;
        Invoke(() =>
        {
            UnregisterCore(name);
            return true;
        });
    }

    /// <summary>Removes all hotkeys registered by this instance.</summary>
    public void UnregisterAll()
    {
        if (_disposed)
            return;
        Invoke(() =>
        {
            UnregisterAllCore();
            return true;
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        try
        {
            Invoke(() =>
            {
                UnregisterAllCore();
                return true;
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to unregister hotkeys during dispose");
        }

        _disposed = true;
        NativeMethods.PostThreadMessage(_threadId, NativeMethods.WM_QUIT, 0, 0);
        if (!_thread.Join(OperationTimeout))
            _logger?.LogWarning("Global hotkey thread did not exit in time");
        _ready.Dispose();

        // Fail anything that was queued after shutdown started.
        while (_work.TryDequeue(out var item))
            item();
    }

    // ------------------------------------------------------------------------------------------

    private T Invoke<T>(Func<T> func)
    {
        if (Environment.CurrentManagedThreadId == _thread.ManagedThreadId)
            return func();

        ObjectDisposedException.ThrowIf(_disposed, this);
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue(() =>
        {
            if (_disposed && Environment.CurrentManagedThreadId != _thread.ManagedThreadId)
            {
                tcs.TrySetException(new ObjectDisposedException(nameof(GlobalHotkeyManager)));
                return;
            }

            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        if (!NativeMethods.PostThreadMessage(_threadId, WM_INVOKE, 0, 0))
        {
            var err = NativeMethods.LastError;
            throw new InvalidOperationException($"Could not reach the hotkey thread: {new Win32Exception(err).Message}");
        }

        if (!tcs.Task.Wait(OperationTimeout))
            throw new TimeoutException("The global hotkey thread did not respond.");
        return tcs.Task.GetAwaiter().GetResult();
    }

    private void MessageLoop()
    {
        try
        {
            _threadId = NativeMethods.GetCurrentThreadId();
            // Force creation of the thread message queue before anyone posts to it.
            NativeMethods.PeekMessage(out _, 0, NativeMethods.WM_APP, NativeMethods.WM_APP, NativeMethods.PM_NOREMOVE);
        }
        catch (Exception ex)
        {
            _startupError = ex;
            _ready.Set();
            return;
        }

        _ready.Set();

        try
        {
            while (true)
            {
                var r = NativeMethods.GetMessage(out var msg, 0, 0, 0);
                if (r == 0)
                    break; // WM_QUIT
                if (r == -1)
                {
                    _logger?.LogError("GetMessage failed in hotkey thread: {Error}", NativeMethods.LastError);
                    break;
                }

                if (msg.message == NativeMethods.WM_HOTKEY)
                    OnHotkey((int)msg.wParam);
                else if (msg.message == WM_INVOKE)
                    DrainWork();
            }
        }
        finally
        {
            // Covers an abnormal loop exit: release everything still registered on this thread.
            UnregisterAllCore();
            DrainWork();
        }
    }

    private void DrainWork()
    {
        while (_work.TryDequeue(out var item))
            item();
    }

    private void OnHotkey(int id)
    {
        if (!_byId.TryGetValue(id, out var name))
            return;

        _logger?.LogDebug("Global hotkey {Name} pressed", name);
        var handler = HotkeyPressed;
        if (handler is null)
            return;

        if (_eventContext is not null)
        {
            _eventContext.Post(_ => handler(this, name), null);
            return;
        }

        try
        {
            handler(this, name);
        }
        catch (Exception ex)
        {
            // Never let a subscriber exception kill the message loop (and the process).
            _logger?.LogError(ex, "HotkeyPressed handler for {Name} threw", name);
        }
    }

    private (bool Ok, string? Error) RegisterCore(string name, HotkeyBinding binding)
    {
        if (binding.VirtualKey is 0 or > 0xFE)
            return (false, $"Hotkey '{binding.DisplayName}' has no valid key.");

        var previous = _byName.TryGetValue(name, out var prev) ? prev : ((int Id, HotkeyBinding Binding)?)null;
        if (previous is { } p && p.Binding.VirtualKey == binding.VirtualKey && p.Binding.Modifiers == binding.Modifiers)
        {
            _byName[name] = (p.Id, binding); // same combination, maybe new display text
            return (true, null);
        }

        // Free the old combination first (re-registering the same combo on one thread would fail).
        if (previous is not null)
            UnregisterCore(name);

        var id = AllocateId();
        var mods = (uint)binding.Modifiers | NativeMethods.MOD_NOREPEAT;
        if (NativeMethods.RegisterHotKey(0, id, mods, binding.VirtualKey))
        {
            _byName[name] = (id, binding);
            _byId[id] = name;
            _logger?.LogInformation("Registered global hotkey {Name} = {Hotkey}", name, binding.DisplayName);
            return (true, null);
        }

        var err = NativeMethods.LastError;
        var error = err == NativeMethods.ERROR_HOTKEY_ALREADY_REGISTERED
            ? $"Hotkey {binding.DisplayName} is already in use by another application (or another function). Choose a different key."
            : $"Hotkey {binding.DisplayName} could not be registered: {new Win32Exception(err).Message} (error {err}).";
        _logger?.LogWarning("Registering hotkey {Name} = {Hotkey} failed: {Error}", name, binding.DisplayName, error);

        // Restore the previous binding so the function keeps working.
        if (previous is { } old)
        {
            var oldId = AllocateId();
            if (NativeMethods.RegisterHotKey(0, oldId, (uint)old.Binding.Modifiers | NativeMethods.MOD_NOREPEAT, old.Binding.VirtualKey))
            {
                _byName[name] = (oldId, old.Binding);
                _byId[oldId] = name;
            }
        }

        return (false, error);
    }

    private void UnregisterCore(string name)
    {
        if (!_byName.Remove(name, out var entry))
            return;
        _byId.Remove(entry.Id);
        if (!NativeMethods.UnregisterHotKey(0, entry.Id))
            _logger?.LogDebug("UnregisterHotKey({Name}) failed: {Error}", name, NativeMethods.LastError);
        else
            _logger?.LogInformation("Unregistered global hotkey {Name}", name);
    }

    private void UnregisterAllCore()
    {
        foreach (var name in _byName.Keys.ToArray())
            UnregisterCore(name);
    }

    private int AllocateId()
    {
        // Application hotkey ids must be in 0x0000..0xBFFF.
        for (var i = 0; i < 0xBFFF; i++)
        {
            var id = _nextId;
            _nextId = _nextId >= 0xBFFF ? 1 : _nextId + 1;
            if (!_byId.ContainsKey(id))
                return id;
        }

        throw new InvalidOperationException("No free hotkey id.");
    }
}
