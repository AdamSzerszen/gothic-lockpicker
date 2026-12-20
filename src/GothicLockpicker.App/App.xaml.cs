using System.Windows;
using System.Windows.Threading;
using GothicLockpicker.App.Localization;
using GothicLockpicker.App.Orchestration;
using GothicLockpicker.App.Services;
using GothicLockpicker.App.ViewModels;
using GothicLockpicker.App.Views;
using GothicLockpicker.Core.Memory;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Session;
using GothicLockpicker.Input;
using GothicLockpicker.Vision;
using GothicLockpicker.Vision.Capture;
using GothicLockpicker.Vision.Detection;
using GothicLockpicker.Vision.Ocr;
using GothicLockpicker.Vision.Profile;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace GothicLockpicker.App;

/// <summary>
/// Composition root: single-instance guard, Serilog, generic host (DI), settings, localization, main window, tray,
/// hotkeys and the mode coordinator.
/// </summary>
public partial class App : Application
{
    private SingleInstance? _singleInstance;
    private IHost? _host;
    private MainWindow? _mainWindow;
    private Microsoft.Extensions.Logging.ILogger? _log;
    private bool _shuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = SingleInstance.TryAcquire(() => Dispatcher.BeginInvoke(() => _mainWindow?.ShowFromTray()));
        if (_singleInstance is null)
        {
            Shutdown(0);
            return;
        }

        var memorySink = new InMemoryLogSink();
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.File(Path.Combine(AppPaths.LogsDirectory, "gothic-lockpicker-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: 20 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .WriteTo.Sink(memorySink, LogEventLevel.Information)
            .CreateLogger();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Fatal(args.ExceptionObject as Exception, "Unhandled exception.");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception.");
            args.SetObserved();
        };

        try
        {
            _host = BuildHost(memorySink);
            Start(_host.Services);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed.");
            MessageBox.Show($"Gothic Lockpicker could not start:\n\n{ex.Message}", "Gothic Lockpicker", MessageBoxButton.OK, MessageBoxImage.Error);
            Log.CloseAndFlush();
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown(1);
        }
    }

    private static IHost BuildHost(InMemoryLogSink memorySink)
    {
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.ClearProviders();
        builder.Services.AddSerilog(Log.Logger, dispose: false);
        var s = builder.Services;

        s.AddSingleton(memorySink);
        s.AddSingleton(sp => new SettingsService(AppPaths.SettingsFile, sp.GetRequiredService<ILogger<SettingsService>>()));
        s.AddSingleton(sp => sp.GetRequiredService<SettingsService>().Settings);

        // Input
        s.AddSingleton(_ => new KeyNameMap(useActiveKeyboardLayout: true));
        s.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            return new GameWindow(() => settings.GameProcessPattern, sp.GetRequiredService<ILogger<GameWindow>>());
        });
        s.AddSingleton<IGameWindow>(sp => sp.GetRequiredService<GameWindow>());
        s.AddSingleton(sp => new KeySender(sp.GetRequiredService<ILogger<KeySender>>()));

        // Vision (one capture shared by reader, watcher and OCR; disposed by the container on exit)
        s.AddSingleton(sp => new WindowCapture(sp.GetRequiredService<IGameWindow>(), sp.GetRequiredService<ILogger<WindowCapture>>()));
        s.AddSingleton<IFrameSource>(sp => sp.GetRequiredService<WindowCapture>());
        s.AddSingleton(sp => LoadVisionProfile(sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<ILogger<App>>()));
        s.AddSingleton(sp => LockDetectorFactory.Create(sp.GetRequiredService<VisionProfile>(), sp.GetRequiredService<ILoggerFactory>()));
        s.AddSingleton(sp => new StableReader(sp.GetRequiredService<IFrameSource>(), sp.GetRequiredService<ILockDetector>(),
            sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<ILogger<StableReader>>()));
        s.AddSingleton<IStateReader>(sp => sp.GetRequiredService<StableReader>());
        s.AddSingleton<IMinigameWatcher>(sp => new MinigameWatcher(sp.GetRequiredService<IFrameSource>(), sp.GetRequiredService<ILockDetector>(),
            sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<ILogger<MinigameWatcher>>()));
        s.AddSingleton<IKeyHintReader>(sp => new KeyHintReader(sp.GetRequiredService<IFrameSource>(), sp.GetRequiredService<VisionProfile>(),
            sp.GetRequiredService<KeyNameMap>(), sp.GetRequiredService<ILogger<KeyHintReader>>()));

        // Orchestration
        s.AddSingleton(sp => new LockMemoryFile(AppPaths.LockMemoryFile, sp.GetRequiredService<ILogger<LockMemoryFile>>()));
        s.AddSingleton(sp => new GameEnvironment(sp.GetRequiredService<GameWindow>()));
        s.AddSingleton<IGameEnvironment>(sp => sp.GetRequiredService<GameEnvironment>());
        s.AddSingleton<ISessionRunner>(sp => new LockpickSessionRunner(sp.GetRequiredService<IStateReader>(), sp.GetRequiredService<KeySender>(),
            sp.GetRequiredService<IGameWindow>(), sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<IFailureSnapshotWriter>(), sp.GetRequiredService<LockMemoryFile>()));
        s.AddSingleton<IFailureSnapshotWriter>(sp => new FailureSnapshotWriter(sp.GetRequiredService<StableReader>(),
            sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<ILogger<FailureSnapshotWriter>>()));
        s.AddSingleton(sp => new ModeCoordinator(sp.GetRequiredService<AppSettings>(), sp.GetRequiredService<IGameEnvironment>(),
            sp.GetRequiredService<ISessionRunner>(), sp.GetRequiredService<IMinigameWatcher>(), sp.GetRequiredService<IKeyHintReader>(),
            sp.GetRequiredService<IFailureSnapshotWriter>(), sp.GetRequiredService<ILoggerFactory>()));

        // UI services (created on the UI thread in Start)
        s.AddSingleton<HotkeyService>();
        s.AddSingleton<CaptureTester>();
        s.AddSingleton<DebugOverlayService>();
        s.AddSingleton<TrayService>();
        s.AddSingleton<StatusViewModel>();
        s.AddSingleton<ConfigurationViewModel>();
        s.AddSingleton<MainViewModel>();
        s.AddSingleton<MainWindow>();
        return builder.Build();
    }

    private static VisionProfile LoadVisionProfile(AppSettings settings, Microsoft.Extensions.Logging.ILogger log)
    {
        try
        {
            var profile = VisionProfile.Load(settings.VisionProfilePath);
            log.LogInformation("Vision profile '{Name}' loaded (detector {Detector}, base {Base}).", profile.Name, profile.Detector, profile.BaseDirectory);
            return profile;
        }
        catch (Exception e) when (settings.VisionProfilePath is not null)
        {
            log.LogError(e, "Custom vision profile {Path} could not be loaded; using the default profile.", settings.VisionProfilePath);
            return VisionProfile.Load();
        }
    }

    private void Start(IServiceProvider sp)
    {
        var settingsService = sp.GetRequiredService<SettingsService>();
        var settings = settingsService.Settings;
        _log = sp.GetRequiredService<ILogger<App>>();
        _log.LogInformation("Gothic Lockpicker {Version} starting (elevated: {Elevated}, settings: {Path}).",
            AppInfo.Version, ElevationInfo.IsCurrentProcessElevated(), settingsService.FilePath);

        LocalizationService.Instance.SetLanguage(settings.Language);

        var coordinator = sp.GetRequiredService<ModeCoordinator>();
        var hotkeys = sp.GetRequiredService<HotkeyService>();
        hotkeys.StartPressed += (_, _) => coordinator.StartManual();
        hotkeys.AbortPressed += (_, _) => coordinator.Abort();
        hotkeys.Apply();

        _mainWindow = sp.GetRequiredService<MainWindow>();
        _mainWindow.CloseRequested += (_, _) => _ = ExitAsync();
        MainWindow = _mainWindow;
        _mainWindow.Show();

        var tray = sp.GetRequiredService<TrayService>();
        tray.ShowRequested += (_, _) => _mainWindow.ShowFromTray();
        tray.ExitRequested += (_, _) => _ = ExitAsync();
        tray.Create();

        var status = sp.GetRequiredService<StatusViewModel>();
        status.SessionFinished += (_, args) =>
        {
            if (_mainWindow.IsInBackground) NotifySessionFinished(tray, args);
        };

        if (!settings.FirstRunWarningAccepted)
        {
            var dialog = new FirstRunWindow { Owner = _mainWindow };
            if (dialog.ShowDialog() == true)
            {
                settings.FirstRunWarningAccepted = true;
                settingsService.NotifyChanged();
            }
            else
            {
                _log.LogInformation("First-run warning declined; exiting.");
                _ = ExitAsync();
                return;
            }
        }

        sp.GetRequiredService<DebugOverlayService>().Start();
        coordinator.Initialize();
    }

    private static void NotifySessionFinished(TrayService tray, SessionFinishedEventArgs e)
    {
        var l = LocalizationService.Instance;
        var title = l.Format("Tray_SessionFinished", StatusTexts.Outcome(e.Result.Outcome));
        var message = l.Format("Tray_SessionDetails", e.Result.KeyPresses, e.Result.Duration.TotalSeconds.ToString("0.0", l.Culture));
        tray.Notify(title, message, warning: e.Result.Outcome != SessionOutcome.Solved);
    }

    /// <summary>Stops sessions (keys released), saves settings and shuts the application down.</summary>
    private async Task ExitAsync()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        _log?.LogInformation("Exiting.");
        // Leave the caller first: it may be the window's Closing handler, where Close() must not be called re-entrantly.
        await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
        try
        {
            if (_host is not null)
            {
                await _host.Services.GetRequiredService<ModeCoordinator>().ShutdownAsync(TimeSpan.FromSeconds(3));
            }
        }
        catch (Exception e)
        {
            _log?.LogWarning(e, "Shutdown of the coordinator failed.");
        }

        try
        {
            if (_mainWindow is not null)
            {
                _mainWindow.AllowClose = true;
                _mainWindow.Close();
            }
        }
        catch (Exception e)
        {
            _log?.LogWarning(e, "Closing the main window failed.");
        }
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_host is not null)
            {
                var sp = _host.Services;
                sp.GetRequiredService<SettingsService>().Flush();
                // Disposes coordinator, hotkeys, overlay, tray, watcher, capture... (singletons created by the container).
                Log.Debug("Disposing services.");
                _host.Dispose();
                _host = null;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error while disposing services.");
        }
        finally
        {
            Log.Information("Exited with code {Code}.", e.ApplicationExitCode);
            Log.CloseAndFlush();
            _singleInstance?.Dispose();
            _singleInstance = null;
        }
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI exception.");
        e.Handled = true;
        MessageBox.Show(e.Exception.Message, "Gothic Lockpicker", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
