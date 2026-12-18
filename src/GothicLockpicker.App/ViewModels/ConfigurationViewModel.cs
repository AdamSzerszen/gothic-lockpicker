using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GothicLockpicker.App.Localization;
using GothicLockpicker.App.Orchestration;
using GothicLockpicker.App.Services;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input;
using Microsoft.Win32;

namespace GothicLockpicker.App.ViewModels;

/// <summary>A minigame key binding row with "press a key" capture.</summary>
public sealed partial class KeyBindingItemViewModel(GameKey key, Action<GameKey, uint> apply) : ObservableObject
{
    public GameKey Key { get; } = key;
    public string LabelKey => "GameKey_" + Key;

    [ObservableProperty] public partial string DisplayName { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsCapturing { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }

    /// <summary>Called by the view with the captured virtual-key code.</summary>
    public void Capture(uint vk)
    {
        IsCapturing = false;
        apply(Key, vk);
    }
}

/// <summary>A global hotkey row (Start / Abort) with capture incl. modifiers.</summary>
public sealed partial class HotkeyItemViewModel(string name, string labelKey, Action<string, uint, HotkeyModifiers> apply) : ObservableObject
{
    public string Name { get; } = name;
    public string LabelKey { get; } = labelKey;

    [ObservableProperty] public partial string DisplayName { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsCapturing { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }

    public void Capture(uint vk, HotkeyModifiers modifiers)
    {
        IsCapturing = false;
        apply(Name, vk, modifiers);
    }
}

public sealed record LanguageOption(string Code, string LabelKey);

/// <summary>Configuration tab. Every change is written into the live <see cref="AppSettings"/> and saved (debounced).</summary>
public sealed partial class ConfigurationViewModel : ObservableObject
{
    private readonly SettingsService _settingsService;
    private readonly AppSettings _s;
    private readonly ModeCoordinator _coordinator;
    private readonly HotkeyService _hotkeys;
    private readonly KeyNameMap _keyNames;
    private readonly LocalizationService _loc = LocalizationService.Instance;

    public ConfigurationViewModel(SettingsService settingsService, ModeCoordinator coordinator, HotkeyService hotkeys, KeyNameMap keyNames)
    {
        _settingsService = settingsService;
        _s = settingsService.Settings;
        _coordinator = coordinator;
        _hotkeys = hotkeys;
        _keyNames = keyNames;

        foreach (var key in Enum.GetValues<GameKey>()) KeyBindings.Add(new KeyBindingItemViewModel(key, ApplyGameKey));
        Hotkeys.Add(new HotkeyItemViewModel(HotkeyService.StartName, "Config_StartHotkey", ApplyHotkey));
        Hotkeys.Add(new HotkeyItemViewModel(HotkeyService.AbortName, "Config_AbortHotkey", ApplyHotkey));

        coordinator.StateChanged += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(IsManualMode));
            OnPropertyChanged(nameof(IsAutoMode));
        });
        hotkeys.RegistrationChanged += (_, _) => RefreshHotkeys();
        RefreshKeys();
        RefreshHotkeys();
    }

    public ObservableCollection<KeyBindingItemViewModel> KeyBindings { get; } = [];
    public ObservableCollection<HotkeyItemViewModel> Hotkeys { get; } = [];

    public IReadOnlyList<LanguageOption> Languages { get; } =
    [
        new("auto", "Language_Auto"),
        new("pl", "Language_Polish"),
        new("en", "Language_English"),
    ];

    // ---------------------------------------------------------------- mode

    public bool IsManualMode
    {
        get => _coordinator.Mode == OperatingMode.Manual;
        set { if (value) SetMode(OperatingMode.Manual); }
    }

    public bool IsAutoMode
    {
        get => _coordinator.Mode == OperatingMode.Auto;
        set { if (value) SetMode(OperatingMode.Auto); }
    }

    private void SetMode(OperatingMode mode)
    {
        if (_coordinator.Mode == mode) return;
        _coordinator.SetMode(mode);
        Changed();
        OnPropertyChanged(nameof(IsManualMode));
        OnPropertyChanged(nameof(IsAutoMode));
    }

    // ---------------------------------------------------------------- simple settings

    public int KeyHoldMs { get => _s.KeyHoldMs; set => SetInt(_s.KeyHoldMs, value, 1, 1000, v => _s.KeyHoldMs = v); }
    public int MoveDelayMs { get => _s.MoveDelayMs; set => SetInt(_s.MoveDelayMs, value, 0, 5000, v => _s.MoveDelayMs = v); }
    public int StableReadTimeoutMs { get => _s.StableReadTimeoutMs; set => SetInt(_s.StableReadTimeoutMs, value, 100, 30000, v => _s.StableReadTimeoutMs = v); }
    public int StableReadIntervalMs { get => _s.StableReadIntervalMs; set => SetInt(_s.StableReadIntervalMs, value, 10, 2000, v => _s.StableReadIntervalMs = v); }
    public int AutoPollIntervalMs { get => _s.AutoPollIntervalMs; set => SetInt(_s.AutoPollIntervalMs, value, 30, 5000, v => _s.AutoPollIntervalMs = v); }
    public int AutoStableFrames { get => _s.AutoStableFrames; set => SetInt(_s.AutoStableFrames, value, 1, 50, v => _s.AutoStableFrames = v); }
    public int MaxReplans { get => _s.MaxReplans; set => SetInt(_s.MaxReplans, value, 0, 50, v => _s.MaxReplans = v); }

    public bool CloudStreaming { get => _s.CloudStreaming; set => SetBool(_s.CloudStreaming, value, v => _s.CloudStreaming = v); }
    public bool SaveFailureSnapshots { get => _s.SaveFailureSnapshots; set => SetBool(_s.SaveFailureSnapshots, value, v => _s.SaveFailureSnapshots = v); }
    public bool ShowDebugOverlay { get => _s.ShowDebugOverlay; set => SetBool(_s.ShowDebugOverlay, value, v => _s.ShowDebugOverlay = v); }

    public string GameProcessPattern
    {
        get => _s.GameProcessPattern;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? new AppSettings().GameProcessPattern : value.Trim();
            if (v == _s.GameProcessPattern) return;
            _s.GameProcessPattern = v;
            Changed();
        }
    }

    public string? VisionProfilePath
    {
        get => _s.VisionProfilePath;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (v == _s.VisionProfilePath) return;
            _s.VisionProfilePath = v;
            Changed();
        }
    }

    public string Language
    {
        get => _s.Language;
        set
        {
            if (string.IsNullOrEmpty(value) || value == _s.Language) return;
            _s.Language = value;
            _loc.SetLanguage(value);
            Changed();
            RefreshKeys();
            RefreshHotkeys();
        }
    }

    private void SetInt(int current, int value, int min, int max, Action<int> set, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        var v = Math.Clamp(value, min, max);
        if (v != current)
        {
            set(v);
            Changed();
        }
        // Re-read even when unchanged so a clamped value is shown.
        OnPropertyChanged(name);
    }

    private void SetBool(bool current, bool value, Action<bool> set, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (value == current) return;
        set(value);
        Changed();
        OnPropertyChanged(name);
    }

    private void Changed() => _settingsService.NotifyChanged();

    [RelayCommand]
    private void BrowseVisionProfile()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Vision profile (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (!string.IsNullOrEmpty(_s.VisionProfilePath))
        {
            try { dialog.InitialDirectory = Path.GetDirectoryName(_s.VisionProfilePath); }
            catch (ArgumentException) { }
        }
        if (dialog.ShowDialog() == true)
        {
            VisionProfilePath = dialog.FileName;
            OnPropertyChanged(nameof(VisionProfilePath));
        }
    }

    [RelayCommand]
    private void ClearVisionProfile()
    {
        VisionProfilePath = null;
        OnPropertyChanged(nameof(VisionProfilePath));
    }

    // ---------------------------------------------------------------- key bindings

    [RelayCommand]
    private void ResetKeyBindings()
    {
        _s.Bindings = KeyBindingSet.Default;
        Changed();
        RefreshKeys();
        RefreshHotkeys();
    }

    [RelayCommand]
    private void ResetHotkeys()
    {
        _s.StartHotkey = HotkeyBinding.DefaultStart;
        _s.AbortHotkey = HotkeyBinding.DefaultAbort;
        Changed();
        _hotkeys.Apply();
    }

    /// <summary>Stops every running capture (only one button captures at a time).</summary>
    public void CancelCaptures()
    {
        foreach (var k in KeyBindings) k.IsCapturing = false;
        foreach (var h in Hotkeys.Where(h => h.IsCapturing)) EndHotkeyCapture(h, null, HotkeyModifiers.None);
    }

    /// <summary>Global hotkeys are suspended while capturing, otherwise RegisterHotKey would swallow the pressed key.</summary>
    public void BeginHotkeyCapture(HotkeyItemViewModel item)
    {
        item.Error = null;
        item.IsCapturing = true;
        _hotkeys.Suspend();
    }

    /// <summary>Ends a hotkey capture; <paramref name="vk"/> null = cancelled.</summary>
    public void EndHotkeyCapture(HotkeyItemViewModel item, uint? vk, HotkeyModifiers modifiers)
    {
        if (!item.IsCapturing) return;
        if (vk is { } key) item.Capture(key, modifiers); // applies and re-registers
        else
        {
            item.IsCapturing = false;
            _hotkeys.Apply();
        }
    }

    private void ApplyGameKey(GameKey key, uint vk)
    {
        var item = KeyBindings.First(k => k.Key == key);
        if (!_keyNames.TryFromVirtualKey(vk, out var binding))
        {
            item.Error = _loc.Get("Config_KeyNotSupported");
            return;
        }
        _s.Bindings = _s.Bindings.With(key, binding);
        Changed();
        RefreshKeys();
        RefreshHotkeys();
    }

    private void ApplyHotkey(string name, uint vk, HotkeyModifiers modifiers)
    {
        var binding = _keyNames.FromVirtualKey(vk, modifiers);
        if (name == HotkeyService.StartName) _s.StartHotkey = binding;
        else _s.AbortHotkey = binding;
        Changed();
        _hotkeys.Apply();
    }

    private void RefreshKeys()
    {
        var bindings = _s.Bindings;
        foreach (var item in KeyBindings)
        {
            var b = bindings.Get(item.Key);
            item.DisplayName = b.DisplayName;
            var duplicate = KeyBindings.Where(o => o.Key != item.Key).Select(o => bindings.Get(o.Key))
                .Any(o => o.ScanCode == b.ScanCode && o.Extended == b.Extended);
            item.Error = duplicate ? _loc.Get("Config_DuplicateKey") : null;
        }
    }

    private void RefreshHotkeys()
    {
        foreach (var item in Hotkeys)
        {
            var isStart = item.Name == HotkeyService.StartName;
            var binding = isStart ? _s.StartHotkey : _s.AbortHotkey;
            var other = isStart ? _s.AbortHotkey : _s.StartHotkey;
            item.DisplayName = binding.DisplayName;
            string? error;
            if (binding.VirtualKey == other.VirtualKey && binding.Modifiers == other.Modifiers)
                error = _loc.Get("Config_HotkeysEqual");
            else if (ConflictsWithGameKey(binding))
                error = _loc.Get("Config_HotkeyGameKeyConflict");
            else if ((isStart ? _hotkeys.StartError : _hotkeys.AbortError) is { } regError)
                error = _loc.Format("Config_HotkeyRegisterFailed", regError);
            else
                error = null;
            item.Error = error;
        }
    }

    private bool ConflictsWithGameKey(HotkeyBinding hotkey)
    {
        if (hotkey.Modifiers != HotkeyModifiers.None) return false;
        return Enum.GetValues<GameKey>().Any(k => _keyNames.ToVirtualKey(_s.Bindings.Get(k)) == hotkey.VirtualKey);
    }
}
