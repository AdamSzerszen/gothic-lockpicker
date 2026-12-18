using System.ComponentModel;
using System.Windows;
using GothicLockpicker.App.ViewModels;

namespace GothicLockpicker.App.Views;

/// <summary>Main window. Minimizing hides it to the tray; closing exits the application.</summary>
public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        // Fit small / highly scaled screens (e.g. 1080p at 125 % = 864 DIP high).
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, work.Width - 40);
        Height = Math.Min(Height, work.Height - 20);
    }

    /// <summary>Raised when the user closes the window (the App decides how to shut down).</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Set by the App during shutdown so <see cref="OnClosing"/> lets the window close.</summary>
    public bool AllowClose { get; set; }

    /// <summary>True while the window is hidden in the tray or minimized.</summary>
    public bool IsInBackground => !IsVisible || WindowState == WindowState.Minimized;

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized) Hide(); // minimize to tray
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (AllowClose) return;
        e.Cancel = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
