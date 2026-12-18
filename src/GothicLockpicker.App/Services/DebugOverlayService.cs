using System.Windows.Threading;
using GothicLockpicker.App.Native;
using GothicLockpicker.App.Views;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input;
using GothicLockpicker.Vision;
using Microsoft.Extensions.Logging;

namespace GothicLockpicker.App.Services;

/// <summary>
/// Shows the <see cref="DebugOverlayWindow"/> over the game window while <see cref="AppSettings.ShowDebugOverlay"/> is on.
/// Detection results arrive from <see cref="StableReader.FrameAnalyzed"/> and the watcher (any thread); only the latest
/// one is kept and the window is refreshed by a UI timer (~10 Hz), so analysis threads are never blocked.
/// </summary>
public sealed class DebugOverlayService : IDisposable
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(3);

    private readonly AppSettings _settings;
    private readonly GameWindow _gameWindow;
    private readonly StableReader _reader;
    private readonly IMinigameWatcher _watcher;
    private readonly ILogger _log;
    private readonly DispatcherTimer _timer;
    private DebugOverlayWindow? _window;
    private DetectionResult? _shown;
    private bool _wasStale;

    public DebugOverlayService(AppSettings settings, GameWindow gameWindow, StableReader reader, IMinigameWatcher watcher,
        ILogger<DebugOverlayService> logger)
    {
        _settings = settings;
        _gameWindow = gameWindow;
        _reader = reader;
        _watcher = watcher;
        _log = logger;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => Tick();
    }

    public void Start()
    {
        _reader.FrameAnalyzed += OnFrameAnalyzed;
        _watcher.MinigameAppeared += OnMinigameAppeared;
        _timer.Start();
    }

    private void OnFrameAnalyzed(object? sender, FrameAnalyzedEventArgs e) => Volatile.Write(ref _latestBox, new Box(e.Result, DateTime.UtcNow));

    private void OnMinigameAppeared(object? sender, DetectionResult e) => Volatile.Write(ref _latestBox, new Box(e, DateTime.UtcNow));

    private sealed record Box(DetectionResult Result, DateTime Time);

    private Box? _latestBox;

    private void Tick()
    {
        try
        {
            if (!_settings.ShowDebugOverlay)
            {
                Hide();
                return;
            }

            var hwnd = _gameWindow.FindWindow();
            if (hwnd == 0 || NativeMethods.IsIconic(hwnd) || !GameWindow.TryGetClientRectOnScreen(hwnd, out var rect) || rect.IsEmpty)
            {
                Hide();
                return;
            }

            if (_window is null)
            {
                _window = new DebugOverlayWindow();
                _window.Show();
            }
            else if (!_window.IsVisible)
            {
                _window.ResetPlacement();
                _window.Show();
            }
            _window.PlaceOver(rect.X, rect.Y, rect.Width, rect.Height);

            var box = Volatile.Read(ref _latestBox);
            var stale = box is null || DateTime.UtcNow - box.Time > StaleAfter;
            var result = stale ? null : box!.Result;
            if (!ReferenceEquals(result, _shown) || stale != _wasStale)
            {
                _shown = result;
                _wasStale = stale;
                _window.SetResult(result, null);
            }
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Debug overlay update failed.");
        }
    }

    private void Hide()
    {
        if (_window is { IsVisible: true }) _window.Hide();
    }

    public void Dispose()
    {
        _timer.Stop();
        _reader.FrameAnalyzed -= OnFrameAnalyzed;
        _watcher.MinigameAppeared -= OnMinigameAppeared;
        _window?.Close();
        _window = null;
    }
}
