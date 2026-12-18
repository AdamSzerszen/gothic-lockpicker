using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using GothicLockpicker.App.Localization;
using GothicLockpicker.App.Orchestration;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Session;

namespace GothicLockpicker.App.Tests;

public sealed partial class LocalizationTests
{
    private static readonly Lazy<Dictionary<string, string>> English = new(() => LoadResx("Strings.resx"));
    private static readonly Lazy<Dictionary<string, string>> Polish = new(() => LoadResx("Strings.pl.resx"));

    private static Dictionary<string, string> LoadResx(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GothicLockpicker.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir.FullName, "src", "GothicLockpicker.App", "Resources", fileName);
        return XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? string.Empty);
    }

    [Fact]
    public void Every_english_key_exists_in_polish_and_vice_versa()
    {
        var missingInPolish = English.Value.Keys.Except(Polish.Value.Keys).ToList();
        var missingInEnglish = Polish.Value.Keys.Except(English.Value.Keys).ToList();
        Assert.True(missingInPolish.Count == 0, "Missing in Strings.pl.resx: " + string.Join(", ", missingInPolish));
        Assert.True(missingInEnglish.Count == 0, "Missing in Strings.resx: " + string.Join(", ", missingInEnglish));
    }

    [Fact]
    public void No_value_is_empty()
    {
        var empty = English.Value.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => "en:" + kv.Key)
            .Concat(Polish.Value.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => "pl:" + kv.Key))
            .ToList();
        Assert.True(empty.Count == 0, "Empty values: " + string.Join(", ", empty));
    }

    [Fact]
    public void Format_placeholders_match_between_languages()
    {
        foreach (var (key, en) in English.Value)
        {
            var pl = Polish.Value[key];
            Assert.True(Placeholders(en).SetEquals(Placeholders(pl)), $"Placeholders differ for {key}: '{en}' vs '{pl}'");
        }
    }

    [Fact]
    public void Polish_texts_use_diacritics()
    {
        Assert.Contains("ę", Polish.Value["Warning_Text"]);
        Assert.Contains("ó", Polish.Value["App_Subtitle"]);
        Assert.Contains("ł", Polish.Value["Warning_Text"]);
    }

    public static TheoryData<string> EnumKeys()
    {
        var data = new TheoryData<string>();
        foreach (var v in Enum.GetValues<SessionOutcome>()) data.Add("Outcome_" + v);
        foreach (var v in Enum.GetValues<SessionPhase>()) data.Add("Phase_" + v);
        foreach (var v in Enum.GetValues<CoordinatorState>()) data.Add("State_" + v);
        foreach (var v in Enum.GetValues<CoordinatorNotice>()) data.Add("Notice_" + v);
        foreach (var v in Enum.GetValues<KeySource>()) data.Add("KeySource_" + v);
        foreach (var v in Enum.GetValues<GameKey>()) data.Add("GameKey_" + v);
        return data;
    }

    [Theory]
    [MemberData(nameof(EnumKeys))]
    public void Enum_values_have_texts(string key)
    {
        Assert.True(English.Value.ContainsKey(key), $"Missing key {key}");
    }

    [Fact]
    public void Resource_manager_returns_polish_and_english_texts()
    {
        var rm = LocalizationService.ResourceManager;
        Assert.Equal(English.Value["Tab_Configuration"], rm.GetString("Tab_Configuration", CultureInfo.GetCultureInfo("en")));
        Assert.Equal(Polish.Value["Tab_Configuration"], rm.GetString("Tab_Configuration", CultureInfo.GetCultureInfo("pl")));
    }

    [Theory]
    [InlineData("auto", "pl-PL", "pl")]
    [InlineData("auto", "en-US", "en")]
    [InlineData("auto", "de-DE", "en")]
    [InlineData("pl", "en-US", "pl")]
    [InlineData("en", "pl-PL", "en")]
    [InlineData(null, "pl-PL", "pl")]
    public void Language_setting_resolves_culture(string? setting, string system, string expected)
    {
        Assert.Equal(expected, LocalizationService.ResolveCulture(setting, CultureInfo.GetCultureInfo(system)).Name);
    }

    private static HashSet<string> Placeholders(string s) => [.. PlaceholderRegex().Matches(s).Select(m => m.Value)];

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex PlaceholderRegex();
}
