using System.Windows.Data;
using System.Windows.Markup;

namespace GothicLockpicker.App.Localization;

/// <summary>
/// <c>{l:Tr KeyName}</c>: a one-way binding to <see cref="LocalizationService"/>'s indexer, so the text follows
/// language changes at runtime.
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }

    public TrExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]")
        {
            Source = LocalizationService.Instance,
            Mode = BindingMode.OneWay,
        };
        return binding.ProvideValue(serviceProvider);
    }
}
