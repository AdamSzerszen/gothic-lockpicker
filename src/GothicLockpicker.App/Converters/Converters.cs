using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace GothicLockpicker.App.Converters;

/// <summary>true → Collapsed, false → Visible.</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>null / empty string / empty collection → Collapsed.</summary>
public sealed class EmptyToCollapsedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        null => Visibility.Collapsed,
        string s => string.IsNullOrWhiteSpace(s) ? Visibility.Collapsed : Visibility.Visible,
        int i => i == 0 ? Visibility.Collapsed : Visibility.Visible,
        System.Collections.ICollection c => c.Count == 0 ? Visibility.Collapsed : Visibility.Visible,
        _ => Visibility.Visible,
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>null / empty → Visible (placeholder texts).</summary>
public sealed class EmptyToVisibleConverter : IValueConverter
{
    private static readonly EmptyToCollapsedConverter Inner = new();

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        Inner.Convert(value, targetType, parameter, culture) is Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// Localization key → localized text (item templates). Use as a MultiBinding converter with a second binding to
/// <c>LocalizationService.Culture</c> so the text refreshes on language changes; values[0] is the key.
/// </summary>
public sealed class LocKeyConverter : IValueConverter, IMultiValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        value is string key ? Localization.LocalizationService.Instance[key] : string.Empty;

    public object Convert(object?[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length > 0 ? Convert(values[0], targetType, parameter, culture) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => [];
}
