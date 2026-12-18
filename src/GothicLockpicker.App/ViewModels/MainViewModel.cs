using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GothicLockpicker.App.Localization;
using GothicLockpicker.App.Orchestration;
using GothicLockpicker.App.Services;
using GothicLockpicker.Core.Abstractions;

namespace GothicLockpicker.App.ViewModels;

/// <summary>Main window: tabs + status bar (mode, monitoring state, game window, elevation warning).</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly ModeCoordinator _coordinator;
    private readonly IGameEnvironment _game;
    private readonly AppSettings _settings;
    private readonly LocalizationService _loc = LocalizationService.Instance;
    private readonly DispatcherTimer _pollTimer;

    public MainViewModel(StatusViewModel status, ConfigurationViewModel configuration, ModeCoordinator coordinator,
        IGameEnvironment game, AppSettings settings, SettingsService settingsService)
    {
        Status = status;
        Configuration = configuration;
        _coordinator = coordinator;
        _game = game;
        _settings = settings;
        Version = AppInfo.Version;

        coordinator.StateChanged += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(Refresh);
        settingsService.Changed += (_, _) =>
        {
            Refresh();
            Status.OnSettingsChanged();
        };
        _loc.LanguageChanged += (_, _) => Refresh();

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _pollTimer.Tick += (_, _) => PollGame();
        _pollTimer.Start();
        PollGame();
        Refresh();
    }

    public StatusViewModel Status { get; }
    public ConfigurationViewModel Configuration { get; }
    public string Version { get; }

    [ObservableProperty] public partial string ModeText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string StateText { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool IsGameFound { get; private set; }
    [ObservableProperty] public partial string GameText { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool ShowElevationWarning { get; private set; }
    [ObservableProperty] public partial string HotkeyHint { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool IsAutoMode { get; private set; }
    [ObservableProperty] public partial bool IsPaused { get; private set; }
    [ObservableProperty] public partial int SelectedTab { get; set; }

    [RelayCommand]
    private void SetManualMode() => SetMode(OperatingMode.Manual);

    [RelayCommand]
    private void SetAutoMode() => SetMode(OperatingMode.Auto);

    [RelayCommand]
    private void TogglePause() => _coordinator.TogglePause();

    private void SetMode(OperatingMode mode)
    {
        if (mode == OperatingMode.Auto) Configuration.IsAutoMode = true;
        else Configuration.IsManualMode = true;
    }

    private void PollGame()
    {
        var found = _game.IsGameWindowFound();
        IsGameFound = found;
        ShowElevationWarning = found && _game.IsInputLikelyBlocked();
        GameText = _loc.Get(found ? "StatusBar_GameFound" : "StatusBar_GameNotFound");
    }

    private void Refresh()
    {
        var mode = _coordinator.Mode;
        IsAutoMode = mode == OperatingMode.Auto;
        var state = _coordinator.State;
        IsPaused = state == CoordinatorState.Paused;
        ModeText = _loc.Get(IsAutoMode ? "Mode_Auto" : "Mode_Manual");
        StateText = StatusTexts.State(state);
        HotkeyHint = IsAutoMode
            ? _loc.Format("StatusBar_HotkeysAuto", _settings.AbortHotkey.DisplayName)
            : _loc.Format("StatusBar_HotkeysManual", _settings.StartHotkey.DisplayName, _settings.AbortHotkey.DisplayName);
        GameText = _loc.Get(IsGameFound ? "StatusBar_GameFound" : "StatusBar_GameNotFound");
    }
}
