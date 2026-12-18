using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input;
using Microsoft.Extensions.Logging;

namespace GothicLockpicker.App.Services;

/// <summary>
/// Registers the Start and Abort hotkeys from the settings with a <see cref="GlobalHotkeyManager"/>.
/// Must be created on the UI thread: hotkey events are posted to its <see cref="SynchronizationContext"/>.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    public const string StartName = "Start";
    public const string AbortName = "Abort";

    private readonly AppSettings _settings;
    private readonly ILogger _log;
    private readonly GlobalHotkeyManager _manager;

    public HotkeyService(AppSettings settings, ILogger<HotkeyService> logger)
    {
        _settings = settings;
        _log = logger;
        _manager = new GlobalHotkeyManager(SynchronizationContext.Current, logger);
        _manager.HotkeyPressed += OnHotkeyPressed;
    }

    public event EventHandler? StartPressed;
    public event EventHandler? AbortPressed;

    /// <summary>Last registration error of the Start hotkey (null = registered).</summary>
    public string? StartError { get; private set; }

    /// <summary>Last registration error of the Abort hotkey (null = registered).</summary>
    public string? AbortError { get; private set; }

    /// <summary>Raised after <see cref="Apply"/> (errors may have changed).</summary>
    public event EventHandler? RegistrationChanged;

    /// <summary>(Re-)registers both hotkeys from the current settings.</summary>
    public void Apply()
    {
        var start = _settings.StartHotkey;
        var abort = _settings.AbortHotkey;
        if (start.VirtualKey == abort.VirtualKey && start.Modifiers == abort.Modifiers)
        {
            // Same combination: only the Abort hotkey can be registered (safety first).
            _manager.Unregister(StartName);
            StartError = "Same as the abort hotkey.";
            AbortError = Register(AbortName, abort);
        }
        else
        {
            // Unregister first so swapping the two keys does not collide with our own registration.
            _manager.UnregisterAll();
            StartError = Register(StartName, start);
            AbortError = Register(AbortName, abort);
        }
        RegistrationChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Temporarily unregisters both hotkeys (while the settings UI captures a new key); <see cref="Apply"/> restores them.</summary>
    public void Suspend() => _manager.UnregisterAll();

    private string? Register(string name, HotkeyBinding binding)
    {
        if (_manager.TryRegister(name, binding, out var error))
        {
            _log.LogDebug("Hotkey {Name} registered: {Key}", name, binding.DisplayName);
            return null;
        }
        _log.LogWarning("Hotkey {Name} ({Key}) could not be registered: {Error}", name, binding.DisplayName, error);
        return error ?? "Registration failed.";
    }

    private void OnHotkeyPressed(object? sender, string name)
    {
        _log.LogDebug("Hotkey pressed: {Name}", name);
        if (name == StartName) StartPressed?.Invoke(this, EventArgs.Empty);
        else if (name == AbortName) AbortPressed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _manager.HotkeyPressed -= OnHotkeyPressed;
        _manager.Dispose();
    }
}
