using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using GothicLockpicker.App.Localization;
using GothicLockpicker.App.ViewModels;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.Extensions.Logging;

namespace GothicLockpicker.App.Services;

/// <summary>
/// Tray icon with context menu (Show, Mode Manual/Auto, Pause/Resume monitoring, Exit) and balloon notifications
/// when a session completes while the main window is hidden or minimized.
/// </summary>
public sealed class TrayService : IDisposable
{
    private readonly MainViewModel _vm;
    private readonly ILogger _log;
    private TaskbarIcon? _icon;

    public TrayService(MainViewModel vm, ILogger<TrayService> logger)
    {
        _vm = vm;
        _log = logger;
    }

    /// <summary>Show / restore the main window.</summary>
    public event EventHandler? ShowRequested;

    /// <summary>Exit the application.</summary>
    public event EventHandler? ExitRequested;

    public void Create()
    {
        var menu = new ContextMenu();
        menu.Items.Add(Item("Tray_Show", new RelayCommandImpl(() => ShowRequested?.Invoke(this, EventArgs.Empty))));
        menu.Items.Add(new Separator());

        var manual = Item("Mode_Manual", _vm.SetManualModeCommand);
        manual.IsCheckable = false;
        manual.SetBinding(MenuItem.IsCheckedProperty, new Binding(nameof(MainViewModel.IsAutoMode)) { Source = _vm, Converter = InvertBool.Instance, Mode = BindingMode.OneWay });
        menu.Items.Add(manual);

        var auto = Item("Mode_Auto", _vm.SetAutoModeCommand);
        auto.SetBinding(MenuItem.IsCheckedProperty, new Binding(nameof(MainViewModel.IsAutoMode)) { Source = _vm, Mode = BindingMode.OneWay });
        menu.Items.Add(auto);

        var pause = Item("Tray_PauseResume", _vm.TogglePauseCommand);
        pause.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(MainViewModel.IsAutoMode)) { Source = _vm, Mode = BindingMode.OneWay });
        menu.Items.Add(pause);

        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Tray_Exit", new RelayCommandImpl(() => ExitRequested?.Invoke(this, EventArgs.Empty))));

        _icon = new TaskbarIcon
        {
            IconSource = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute)),
            ToolTipText = "Gothic Lockpicker",
            ContextMenu = menu,
            MenuActivation = PopupActivationMode.RightClick,
            DoubleClickCommand = new RelayCommandImpl(() => ShowRequested?.Invoke(this, EventArgs.Empty)),
            NoLeftClickDelay = true,
        };
        _icon.LeftClickCommand = _icon.DoubleClickCommand;
        // No efficiency mode: it would lower the priority / timer resolution of the whole process (key timing).
        _icon.ForceCreate(enablesEfficiencyMode: false);
    }

    public void Notify(string title, string message, bool warning)
    {
        try
        {
            _icon?.ShowNotification(title, message, warning ? NotificationIcon.Warning : NotificationIcon.Info);
        }
        catch (Exception e)
        {
            _log.LogDebug(e, "Tray notification failed.");
        }
    }

    private static MenuItem Item(string key, ICommand command)
    {
        var item = new MenuItem { Command = command };
        item.SetBinding(HeaderedItemsControl.HeaderProperty, new Binding($"[{key}]") { Source = LocalizationService.Instance, Mode = BindingMode.OneWay });
        return item;
    }

    public void Dispose()
    {
        _icon?.Dispose();
        _icon = null;
    }

    private sealed class RelayCommandImpl(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }

    private sealed class InvertBool : IValueConverter
    {
        public static InvertBool Instance { get; } = new();
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => value is bool b ? !b : value;
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => value is bool b ? !b : value;
    }
}
