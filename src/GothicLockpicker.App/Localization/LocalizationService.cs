using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace GothicLockpicker.App.Localization;

/// <summary>
/// UI strings from Resources/Strings.resx (English, neutral) and Strings.pl.resx. XAML binds to the indexer
/// (<c>{l:Tr Key}</c>), so switching the language updates the UI immediately.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public const string ResourceBaseName = "GothicLockpicker.App.Resources.Strings";

    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl");

    public static LocalizationService Instance { get; } = new();

    public static ResourceManager ResourceManager { get; } = new(ResourceBaseName, typeof(LocalizationService).Assembly);

    private CultureInfo _culture = English;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised after the language changed (code-generated texts should be refreshed).</summary>
    public event EventHandler? LanguageChanged;

    public CultureInfo Culture => _culture;

    /// <summary>Localized string for <paramref name="key"/>; "[key]" when missing.</summary>
    public string this[string key] => Get(key);

    public string Get(string key) => ResourceManager.GetString(key, _culture) ?? $"[{key}]";

    public string Format(string key, params object?[] args) => string.Format(_culture, Get(key), args);

    /// <summary>Applies the language setting ("auto", "pl", "en").</summary>
    public void SetLanguage(string? setting)
    {
        var culture = ResolveCulture(setting, CultureInfo.InstalledUICulture);
        if (culture.Name == _culture.Name) return;
        _culture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Culture)));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>"auto" = system UI language: Polish for "pl*", otherwise English.</summary>
    public static CultureInfo ResolveCulture(string? setting, CultureInfo systemUiCulture) =>
        setting?.Trim().ToLowerInvariant() switch
        {
            "pl" => Polish,
            "en" => English,
            _ => systemUiCulture.TwoLetterISOLanguageName == "pl" ? Polish : English,
        };
}
