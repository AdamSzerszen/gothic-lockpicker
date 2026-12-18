using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GothicLockpicker.App.Localization;
using GothicLockpicker.App.Orchestration;
using GothicLockpicker.App.Services;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Session;
using Microsoft.Extensions.Logging;

namespace GothicLockpicker.App.ViewModels;

/// <summary>A finished session in the history list.</summary>
public sealed partial class HistoryItemViewModel : ObservableObject
{
    public HistoryItemViewModel(SessionFinishedEventArgs e)
    {
        Time = DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Mode = e.Mode;
        Outcome = e.Result.Outcome;
        Message = e.Result.Message;
        KeyPresses = e.Result.KeyPresses;
        Duration = e.Result.Duration.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s";
        PicksBroken = e.Result.PicksBroken;
        LockpicksRemaining = e.Result.LockpicksRemaining;
    }

    public string Time { get; }
    public OperatingMode Mode { get; }
    public SessionOutcome Outcome { get; }
    public string Message { get; }
    public int KeyPresses { get; }
    public string Duration { get; }
    public int PicksBroken { get; }
    public int? LockpicksRemaining { get; }
    public bool IsSuccess => Outcome == SessionOutcome.Solved;

    public string OutcomeText => StatusTexts.Outcome(Outcome);
    public string ModeText => LocalizationService.Instance[Mode == OperatingMode.Auto ? "Mode_Auto" : "Mode_Manual"];
    public string PicksText => PicksBroken > 0 ? LocalizationService.Instance.Format("History_PicksBroken", PicksBroken) : string.Empty;

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(OutcomeText));
        OnPropertyChanged(nameof(ModeText));
        OnPropertyChanged(nameof(PicksText));
    }
}

/// <summary>Localized texts for Core enums.</summary>
public static class StatusTexts
{
    private static LocalizationService L => LocalizationService.Instance;

    public static string Outcome(SessionOutcome outcome) => L.Get("Outcome_" + outcome);

    public static string Phase(SessionPhase phase) => L.Get("Phase_" + phase);

    public static string State(CoordinatorState state) => L.Get("State_" + state);

    public static string Notice(CoordinatorNotice notice, string? detail) => notice switch
    {
        CoordinatorNotice.SnapshotSaved => L.Format("Notice_SnapshotSaved", detail),
        _ => L.Get("Notice_" + notice),
    };

    public static string KeySource(KeySource source) => L.Get("KeySource_" + source);
}

/// <summary>Status tab: live state of the coordinator, last detection, learned links, history and log.</summary>
public sealed partial class StatusViewModel : ObservableObject
{
    private const int MaxHistory = 30;
    private const int MaxLogEntries = 600;
    private static readonly TimeSpan StartButtonFocusWait = TimeSpan.FromSeconds(5);

    private readonly ModeCoordinator _coordinator;
    private readonly AppSettings _settings;
    private readonly CaptureTester _captureTester;
    private readonly ILogger _log;
    private readonly Dispatcher _dispatcher;
    private readonly LocalizationService _loc = LocalizationService.Instance;

    private SessionPhase? _phase;
    private CoordinatorNotice? _notice;
    private string? _noticeDetail;
    private KeySource _keySource = Orchestration.KeySource.Settings;
    private KeyBindingSet _keys;

    public StatusViewModel(ModeCoordinator coordinator, AppSettings settings, CaptureTester captureTester, InMemoryLogSink logSink,
        ILogger<StatusViewModel> logger)
    {
        _coordinator = coordinator;
        _settings = settings;
        _captureTester = captureTester;
        _log = logger;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _keys = settings.Bindings;

        foreach (var entry in logSink.Snapshot()) LogEntries.Add(entry);
        logSink.EntryAdded += (_, e) => _dispatcher.BeginInvoke(DispatcherPriority.Background, () => AddLog(e));

        coordinator.StateChanged += (_, _) => Post(RefreshState);
        coordinator.Progress += (_, e) => Post(() => OnProgress(e));
        coordinator.SessionStarted += (_, _) => Post(OnSessionStarted);
        coordinator.SessionFinished += (_, e) => Post(() => OnSessionFinished(e));
        coordinator.KeysInUse += (_, e) => Post(() => SetKeys(e.Bindings, e.Source));
        coordinator.Notice += (_, e) => Post(() => SetNotice(e.Notice, e.Detail));
        _loc.LanguageChanged += (_, _) => RefreshTexts();

        RebuildKeys();
        RefreshState();
    }

    public ObservableCollection<LogEntry> LogEntries { get; } = [];
    public ObservableCollection<HistoryItemViewModel> History { get; } = [];
    public ObservableCollection<KeyValuePair<string, string>> KeysInUse { get; } = [];

    [ObservableProperty] public partial CoordinatorState State { get; private set; }
    [ObservableProperty] public partial string StateText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string PhaseText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string MessageText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string NoticeText { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool NoticeIsWarning { get; private set; }
    [ObservableProperty] public partial bool IsAutoMode { get; private set; }
    [ObservableProperty] public partial bool IsPaused { get; private set; }
    [ObservableProperty] public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial string PauseButtonText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string KeySourceText { get; private set; } = string.Empty;

    [ObservableProperty] public partial IReadOnlyList<PlateRowModel> Plates { get; private set; } = [];
    [ObservableProperty] public partial string DetectionText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string LockpicksText { get; private set; } = "–";
    [ObservableProperty] public partial IReadOnlyList<string> LinkHeader { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<LinkRowModel> LinksLeft { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<LinkRowModel> LinksRight { get; private set; } = [];
    [ObservableProperty] public partial string LinksSummary { get; private set; } = string.Empty;
    [ObservableProperty] public partial string PlanText { get; private set; } = string.Empty;
    [ObservableProperty] public partial int PlanCount { get; private set; }
    [ObservableProperty] public partial int KeyPresses { get; private set; }

    [ObservableProperty] public partial BitmapSource? CaptureImage { get; private set; }
    [ObservableProperty] public partial string CaptureText { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool IsCapturing { get; private set; }

    /// <summary>Last session result, for tray notifications.</summary>
    public event EventHandler<SessionFinishedEventArgs>? SessionFinished;

    [RelayCommand]
    private void Start()
    {
        var result = _coordinator.StartManual(StartButtonFocusWait);
        if (result == ManualStartResult.Started && _coordinator.State == CoordinatorState.WaitingForGameFocus)
            SetNotice(null, _loc.Get("Notice_SwitchToGame"), warning: false);
    }

    [RelayCommand]
    private void Abort() => _coordinator.Abort();

    [RelayCommand]
    private void TogglePause() => _coordinator.TogglePause();

    [RelayCommand]
    private static void OpenLogsFolder() => OpenFolder(AppPaths.LogsDirectory);

    [RelayCommand]
    private static void OpenSnapshotsFolder() => OpenFolder(AppPaths.SnapshotsDirectory);

    [RelayCommand]
    private void ClearLog() => LogEntries.Clear();

    [RelayCommand]
    private async Task TestCaptureAsync()
    {
        if (IsCapturing) return;
        IsCapturing = true;
        CaptureText = _loc.Get("Capture_InProgress");
        try
        {
            var result = await _captureTester.RunAsync();
            CaptureImage = result.Thumbnail;
            ShowDetection(result.Detection);
            CaptureText = result.Thumbnail is null
                ? _loc.Get("Capture_NoFrame")
                : _loc.Format("Capture_Result", result.FrameWidth, result.FrameHeight,
                    result.Detection.MinigameVisible ? _loc.Get("Common_Yes") : _loc.Get("Common_No"),
                    result.Detection.PlateCount, result.Detection.Confidence.ToString("0.00", _loc.Culture))
                  + (string.IsNullOrEmpty(result.Detection.Diagnostics) ? string.Empty : "\n" + result.Detection.Diagnostics);
        }
        catch (Exception e)
        {
            _log.LogError(e, "Test capture failed.");
            CaptureText = _loc.Format("Capture_Failed", e.Message);
        }
        finally
        {
            IsCapturing = false;
        }
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private void Post(Action action)
    {
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.BeginInvoke(action);
    }

    private void AddLog(LogEntry entry)
    {
        LogEntries.Add(entry);
        while (LogEntries.Count > MaxLogEntries) LogEntries.RemoveAt(0);
    }

    private void RefreshState()
    {
        State = _coordinator.State;
        IsAutoMode = _coordinator.Mode == OperatingMode.Auto;
        IsPaused = State == CoordinatorState.Paused;
        IsRunning = State is CoordinatorState.Running or CoordinatorState.WaitingForGameFocus;
        StateText = State == CoordinatorState.Running && _phase is { } p
            ? $"{StatusTexts.State(State)} – {StatusTexts.Phase(p)}"
            : StatusTexts.State(State);
        PauseButtonText = _loc.Get(IsPaused ? "Status_Resume" : "Status_Pause");
        if (!IsRunning && _coordinator.Mode == OperatingMode.Manual && _keySource != Orchestration.KeySource.Settings)
            SetKeys(_settings.Bindings, Orchestration.KeySource.Settings);
    }

    private void OnSessionStarted()
    {
        _phase = null;
        PhaseText = string.Empty;
        MessageText = string.Empty;
        PlanText = string.Empty;
        PlanCount = 0;
        KeyPresses = 0;
        LinksLeft = LinksRight = [];
        LinkHeader = [];
        LinksSummary = string.Empty;
        SetNotice(null, string.Empty, warning: false);
        RefreshState();
    }

    private void OnProgress(SessionEvent e)
    {
        _phase = e.Phase;
        PhaseText = StatusTexts.Phase(e.Phase);
        MessageText = e.Message;
        KeyPresses = e.KeyPresses;
        if (e.Detection is { } d) ShowDetection(d);
        if (e.Links is { } links)
        {
            LinkHeader = DisplayBuilder.BuildLinkHeader(links);
            LinksLeft = DisplayBuilder.BuildLinks(links, Direction.Left);
            LinksRight = DisplayBuilder.BuildLinks(links, Direction.Right);
            LinksSummary = _loc.Format("Links_Unknown", links.UnknownCount);
        }
        PlanText = DisplayBuilder.FormatPlan(e.RemainingPlan);
        PlanCount = e.RemainingPlan.Count;
        RefreshState();
    }

    private void OnSessionFinished(SessionFinishedEventArgs e)
    {
        History.Insert(0, new HistoryItemViewModel(e));
        while (History.Count > MaxHistory) History.RemoveAt(History.Count - 1);
        MessageText = e.Result.Message;
        PlanText = string.Empty;
        PlanCount = 0;
        if (e.Result.LockpicksRemaining is { } picks) LockpicksText = picks.ToString(_loc.Culture);
        if (e.Result.Outcome == SessionOutcome.OutOfLockpicks) SetNotice(null, _loc.Get("Notice_OutOfLockpicks"), warning: true);
        _phase = null;
        RefreshState();
        SessionFinished?.Invoke(this, e);
    }

    private void ShowDetection(DetectionResult d)
    {
        Plates = DisplayBuilder.BuildPlates(d);
        DetectionText = d.MinigameVisible
            ? _loc.Format("Detection_Summary", d.PlateCount, d.SelectedPlate >= 0 ? (d.SelectedPlate + 1).ToString(_loc.Culture) : "?",
                d.Confidence.ToString("0.00", _loc.Culture))
            : _loc.Get("Detection_NotVisible");
        if (d.LockpicksRemaining is { } picks) LockpicksText = picks.ToString(_loc.Culture);
    }

    private void SetKeys(KeyBindingSet bindings, KeySource source)
    {
        _keys = bindings;
        _keySource = source;
        RebuildKeys();
    }

    /// <summary>Settings changed while idle in Manual mode: show the configured keys.</summary>
    public void OnSettingsChanged()
    {
        if (!IsRunning && _keySource == Orchestration.KeySource.Settings) SetKeys(_settings.Bindings, Orchestration.KeySource.Settings);
    }

    private void RebuildKeys()
    {
        KeysInUse.Clear();
        foreach (var key in Enum.GetValues<GameKey>())
            KeysInUse.Add(new KeyValuePair<string, string>(_loc.Get("GameKey_" + key), _keys.Get(key).DisplayName));
        KeySourceText = StatusTexts.KeySource(_keySource);
    }

    private void SetNotice(CoordinatorNotice notice, string? detail)
    {
        _notice = notice;
        _noticeDetail = detail;
        NoticeText = StatusTexts.Notice(notice, detail);
        NoticeIsWarning = notice is not (CoordinatorNotice.SnapshotSaved or CoordinatorNotice.Aborted);
    }

    private void SetNotice(CoordinatorNotice? notice, string text, bool warning)
    {
        _notice = notice;
        _noticeDetail = null;
        NoticeText = text;
        NoticeIsWarning = warning;
    }

    private void RefreshTexts()
    {
        if (_phase is { } p) PhaseText = StatusTexts.Phase(p);
        if (_notice is { } n) NoticeText = StatusTexts.Notice(n, _noticeDetail);
        foreach (var h in History) h.RefreshTexts();
        RebuildKeys();
        RefreshState();
    }
}
