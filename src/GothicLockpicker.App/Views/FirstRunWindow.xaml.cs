using System.Windows;

namespace GothicLockpicker.App.Views;

/// <summary>First-run warning (save the game / carry spare lockpicks). DialogResult true = accepted.</summary>
public partial class FirstRunWindow : Window
{
    public FirstRunWindow() => InitializeComponent();

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
