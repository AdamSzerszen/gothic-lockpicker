using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GothicLockpicker.App.ViewModels;
using GothicLockpicker.Core.Abstractions;

namespace GothicLockpicker.App.Views;

/// <summary>
/// "Press a key" capture: clicking a key button arms it; the next WPF KeyDown is converted with
/// <see cref="KeyInterop.VirtualKeyFromKey"/> and handed to the view model. Esc cancels.
/// </summary>
public partial class ConfigurationView : UserControl
{
    public ConfigurationView() => InitializeComponent();

    private ConfigurationViewModel? Vm => DataContext as ConfigurationViewModel;

    private void OnCaptureGameKey(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: KeyBindingItemViewModel item } button) return;
        Vm?.CancelCaptures();
        item.Error = null;
        item.IsCapturing = true;
        button.Focus();
    }

    private void OnCaptureHotkey(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HotkeyItemViewModel item } button) return;
        Vm?.CancelCaptures();
        Vm?.BeginHotkeyCapture(item);
        button.Focus();
    }

    private void OnGameKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not Button { DataContext: KeyBindingItemViewModel { IsCapturing: true } item }) return;
        e.Handled = true;
        var key = RealKey(e);
        if (key == Key.Escape)
        {
            item.IsCapturing = false;
            return;
        }
        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;
        item.Capture(vk);
    }

    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not Button { DataContext: HotkeyItemViewModel { IsCapturing: true } item }) return;
        e.Handled = true;
        var key = RealKey(e);
        if (key == Key.Escape)
        {
            Vm?.EndHotkeyCapture(item, null, HotkeyModifiers.None);
            return;
        }
        if (IsModifier(key)) return; // wait for the actual key
        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;
        Vm?.EndHotkeyCapture(item, vk, ToModifiers(Keyboard.Modifiers));
    }

    private void OnCaptureLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        switch ((sender as FrameworkElement)?.DataContext)
        {
            case KeyBindingItemViewModel { IsCapturing: true } k:
                k.IsCapturing = false;
                break;
            case HotkeyItemViewModel { IsCapturing: true } h:
                Vm?.EndHotkeyCapture(h, null, HotkeyModifiers.None);
                break;
        }
    }

    private static Key RealKey(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey,
        Key.ImeProcessed => e.ImeProcessedKey,
        Key.DeadCharProcessed => e.DeadCharProcessedKey,
        _ => e.Key,
    };

    private static bool IsModifier(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    private static HotkeyModifiers ToModifiers(ModifierKeys m)
    {
        var result = HotkeyModifiers.None;
        if (m.HasFlag(ModifierKeys.Control)) result |= HotkeyModifiers.Control;
        if (m.HasFlag(ModifierKeys.Alt)) result |= HotkeyModifiers.Alt;
        if (m.HasFlag(ModifierKeys.Shift)) result |= HotkeyModifiers.Shift;
        if (m.HasFlag(ModifierKeys.Windows)) result |= HotkeyModifiers.Win;
        return result;
    }
}
