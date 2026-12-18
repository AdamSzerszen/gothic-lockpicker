using GothicLockpicker.App.Orchestration;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Session;

namespace GothicLockpicker.App.Tests;

public sealed class ModeCoordinatorTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly AppSettings _settings = new() { Mode = OperatingMode.Manual };
    private readonly FakeGame _game = new();
    private readonly FakeRunner _runner = new();
    private readonly FakeWatcher _watcher = new();
    private readonly FakeSnapshots _snapshots = new();
    private readonly List<CoordinatorNotice> _notices = [];
    private readonly List<SessionFinishedEventArgs> _finished = [];
    private readonly List<KeysInUseEventArgs> _keys = [];
    private KeyHints _hints = KeyHints.Empty;
    private ModeCoordinator? _sut;

    private ModeCoordinator Create()
    {
        _sut = new ModeCoordinator(_settings, _game, _runner, _watcher, new FakeHintReader(_hints), _snapshots);
        _sut.Notice += (_, e) => { lock (_notices) _notices.Add(e.Notice); };
        _sut.SessionFinished += (_, e) => { lock (_finished) _finished.Add(e); };
        _sut.KeysInUse += (_, e) => { lock (_keys) _keys.Add(e); };
        _sut.Initialize();
        return _sut;
    }

    public void Dispose() => _sut?.Dispose();

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not reached.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Manual_start_runs_session_with_settings_bindings_and_returns_to_idle()
    {
        var bindings = KeyBindingSet.Default with { MoveLeft = new KeyBinding("J", 0x24) };
        _settings.Bindings = bindings;
        var sut = Create();

        Assert.Equal(CoordinatorState.Idle, sut.State);
        Assert.Equal(ManualStartResult.Started, sut.StartManual());
        var manual = sut.ManualSessionTask!;
        await _runner.WaitStartedAsync();
        Assert.Equal(CoordinatorState.Running, sut.State);
        Assert.Same(bindings, _runner.Calls.Single());
        Assert.Equal(KeySource.Settings, _keys.Single().Source);

        _runner.Complete(new SessionRunResult(FakeRunner.Result(SessionOutcome.Solved)));
        await manual.WaitAsync(Timeout);
        await WaitUntilAsync(() => sut.State == CoordinatorState.Idle);
        Assert.Equal(SessionOutcome.Solved, _finished.Single().Result.Outcome);
        Assert.Equal(OperatingMode.Manual, _finished.Single().Mode);
        Assert.Empty(_snapshots.Saved);
    }

    [Fact]
    public async Task Manual_start_is_ignored_while_a_session_is_running()
    {
        var sut = Create();
        Assert.Equal(ManualStartResult.Started, sut.StartManual());
        var manual = sut.ManualSessionTask!;
        await _runner.WaitStartedAsync();

        Assert.Equal(ManualStartResult.AlreadyRunning, sut.StartManual());
        Assert.Equal(ManualStartResult.AlreadyRunning, sut.StartManual(TimeSpan.FromSeconds(1)));
        Assert.Equal(1, _runner.CallCount);

        _runner.Complete(new SessionRunResult(FakeRunner.Result(SessionOutcome.Solved)));
        await manual.WaitAsync(Timeout);
        await WaitUntilAsync(() => sut.ManualSessionTask is null);
        Assert.Equal(ManualStartResult.Started, sut.StartManual());
        await _runner.WaitStartedAsync();
        Assert.Equal(2, _runner.CallCount);
        sut.Abort();
    }

    [Fact]
    public void Manual_start_requires_game_window()
    {
        _game.Found = false;
        var sut = Create();
        Assert.Equal(ManualStartResult.GameNotFound, sut.StartManual());
        Assert.Contains(CoordinatorNotice.GameNotFound, _notices);
        Assert.Equal(0, _runner.CallCount);
    }

    [Fact]
    public void Manual_start_from_hotkey_requires_game_in_foreground()
    {
        _game.Foreground = false;
        var sut = Create();
        Assert.Equal(ManualStartResult.GameNotFocused, sut.StartManual());
        Assert.Contains(CoordinatorNotice.BringGameToFront, _notices);
        Assert.Equal(0, _runner.CallCount);
        Assert.Equal(CoordinatorState.Idle, sut.State);
    }

    [Fact]
    public async Task Manual_start_from_button_waits_for_the_game_to_come_to_front()
    {
        _game.Foreground = false;
        var sut = Create();
        Assert.Equal(ManualStartResult.Started, sut.StartManual(TimeSpan.FromSeconds(5)));
        var manual = sut.ManualSessionTask!;
        Assert.Equal(CoordinatorState.WaitingForGameFocus, sut.State);
        await Task.Delay(150);
        Assert.Equal(0, _runner.CallCount);

        _game.Foreground = true;
        await _runner.WaitStartedAsync();
        Assert.Equal(CoordinatorState.Running, sut.State);
        sut.Abort();
        await manual.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Manual_start_from_button_gives_up_when_the_game_stays_in_background()
    {
        _game.Foreground = false;
        var sut = Create();
        Assert.Equal(ManualStartResult.Started, sut.StartManual(TimeSpan.FromMilliseconds(200)));
        var manual = sut.ManualSessionTask!;
        await manual.WaitAsync(Timeout);
        await WaitUntilAsync(() => sut.State == CoordinatorState.Idle);
        Assert.Equal(0, _runner.CallCount);
        Assert.Contains(CoordinatorNotice.BringGameToFront, _notices);
    }

    [Fact]
    public async Task Abort_cancels_running_manual_session()
    {
        var sut = Create();
        sut.StartManual();
        var manual = sut.ManualSessionTask!;
        await _runner.WaitStartedAsync();

        sut.Abort();
        await manual.WaitAsync(Timeout);
        await WaitUntilAsync(() => sut.State == CoordinatorState.Idle);
        Assert.Equal(SessionOutcome.Aborted, _finished.Single().Result.Outcome);
        Assert.Contains(CoordinatorNotice.Aborted, _notices);
        Assert.Empty(_snapshots.Saved);
    }

    [Fact]
    public void Start_hotkey_in_auto_mode_is_rejected()
    {
        _settings.Mode = OperatingMode.Auto;
        var sut = Create();
        Assert.Equal(ManualStartResult.WrongMode, sut.StartManual());
        Assert.Contains(CoordinatorNotice.StartOnlyInManualMode, _notices);
        Assert.Equal(0, _runner.CallCount);
    }

    [Fact]
    public void Initialize_in_auto_mode_starts_monitoring()
    {
        _settings.Mode = OperatingMode.Auto;
        var sut = Create();
        Assert.True(_watcher.IsRunning);
        Assert.Equal(CoordinatorState.Monitoring, sut.State);
    }

    [Fact]
    public void Switching_modes_starts_and_stops_the_watcher()
    {
        var sut = Create();
        Assert.False(_watcher.IsRunning);

        sut.SetMode(OperatingMode.Auto);
        Assert.True(_watcher.IsRunning);
        Assert.Equal(OperatingMode.Auto, _settings.Mode);
        Assert.Equal(CoordinatorState.Monitoring, sut.State);

        sut.SetMode(OperatingMode.Manual);
        Assert.False(_watcher.IsRunning);
        Assert.Equal(OperatingMode.Manual, _settings.Mode);
        Assert.Equal(CoordinatorState.Idle, sut.State);

        sut.SetMode(OperatingMode.Auto);
        Assert.True(_watcher.IsRunning);
        Assert.Equal(2, _watcher.StartCount);
    }

    [Fact]
    public async Task Switching_to_auto_cancels_a_running_manual_session()
    {
        var sut = Create();
        sut.StartManual();
        var manual = sut.ManualSessionTask!;
        await _runner.WaitStartedAsync();

        sut.SetMode(OperatingMode.Auto);
        await manual.WaitAsync(Timeout);
        await WaitUntilAsync(() => _finished.Count == 1);
        Assert.Equal(SessionOutcome.Aborted, _finished.Single().Result.Outcome);
        Assert.True(_watcher.IsRunning);
    }

    [Fact]
    public async Task Auto_mode_runs_session_with_ocr_keys_and_rearms_after_close()
    {
        _settings.Mode = OperatingMode.Auto;
        var ocrLeft = new KeyBinding("Left", 0x4B, true);
        _hints = new KeyHints(new Dictionary<GameKey, KeyBinding> { [GameKey.MoveLeft] = ocrLeft }, 0.9, "Left");
        var sut = Create();

        _watcher.Appear();
        await _runner.WaitStartedAsync();
        Assert.Equal(CoordinatorState.Running, sut.State);
        Assert.Equal(ocrLeft, _runner.Calls.Single().MoveLeft);
        Assert.Equal(KeySource.OcrWithFallback, _keys.Single().Source);

        _runner.Complete(new SessionRunResult(FakeRunner.Result(SessionOutcome.Solved)));
        await WaitUntilAsync(() => sut.State == CoordinatorState.WaitingForClose);
        Assert.Equal(OperatingMode.Auto, _finished.Single().Mode);

        _watcher.Close();
        Assert.Equal(CoordinatorState.Monitoring, sut.State);
    }

    [Fact]
    public async Task Abort_in_auto_mode_cancels_session_and_pauses_monitoring()
    {
        _settings.Mode = OperatingMode.Auto;
        var sut = Create();
        _watcher.Appear();
        await _runner.WaitStartedAsync();

        sut.Abort();
        await sut.AutoSessionTask!.WaitAsync(Timeout);
        Assert.Equal(CoordinatorState.Paused, sut.State);
        Assert.False(_watcher.IsRunning);
        Assert.Equal(SessionOutcome.Aborted, _finished.Single().Result.Outcome);

        sut.ResumeMonitoring();
        Assert.Equal(CoordinatorState.Monitoring, sut.State);
        Assert.True(_watcher.IsRunning);
    }

    [Fact]
    public void Toggle_pause_switches_between_monitoring_and_paused()
    {
        _settings.Mode = OperatingMode.Auto;
        var sut = Create();
        sut.TogglePause();
        Assert.Equal(CoordinatorState.Paused, sut.State);
        Assert.False(_watcher.IsRunning);
        sut.TogglePause();
        Assert.Equal(CoordinatorState.Monitoring, sut.State);
        Assert.True(_watcher.IsRunning);
    }

    [Theory]
    [InlineData(SessionOutcome.Failed, true, true)]
    [InlineData(SessionOutcome.Unsolvable, true, true)]
    [InlineData(SessionOutcome.Solved, true, false)]
    [InlineData(SessionOutcome.Failed, false, false)]
    public async Task Failure_snapshot_is_saved_only_for_failures_when_enabled(SessionOutcome outcome, bool enabled, bool expected)
    {
        _settings.SaveFailureSnapshots = enabled;
        var sut = Create();
        sut.StartManual();
        var manual = sut.ManualSessionTask!;
        await _runner.WaitStartedAsync();
        _runner.Complete(new SessionRunResult(FakeRunner.Result(outcome)));
        await manual.WaitAsync(Timeout);
        await WaitUntilAsync(() => _finished.Count == 1);

        Assert.Equal(expected, _snapshots.Saved.Count == 1);
        Assert.Equal(expected ? "snap" : null, _finished.Single().SnapshotPath);
    }

    [Fact]
    public async Task Blocked_input_raises_administrator_notice()
    {
        var sut = Create();
        sut.StartManual();
        var manual = sut.ManualSessionTask!;
        await _runner.WaitStartedAsync();
        _runner.Complete(new SessionRunResult(FakeRunner.Result(SessionOutcome.Failed), InputBlocked: true));
        await manual.WaitAsync(Timeout);
        await WaitUntilAsync(() => _finished.Count == 1);

        Assert.Contains(CoordinatorNotice.InputBlocked, _notices);
        Assert.True(_finished.Single().InputBlocked);
    }

    [Fact]
    public async Task Likely_blocked_input_warns_but_still_starts()
    {
        _game.Blocked = true;
        var sut = Create();
        Assert.Equal(ManualStartResult.Started, sut.StartManual());
        var manual = sut.ManualSessionTask!;
        await _runner.WaitStartedAsync();
        Assert.Contains(CoordinatorNotice.InputLikelyBlocked, _notices);
        sut.Abort();
        await manual.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Shutdown_cancels_sessions()
    {
        var sut = Create();
        sut.StartManual();
        var manual = sut.ManualSessionTask!;
        await _runner.WaitStartedAsync();
        await sut.ShutdownAsync(Timeout);
        await WaitUntilAsync(() => _finished.Count == 1);
        Assert.Equal(SessionOutcome.Aborted, _finished.Single().Result.Outcome);
    }
}
