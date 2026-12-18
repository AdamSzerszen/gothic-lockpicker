using GothicLockpicker.App.Services;
using GothicLockpicker.Core.Abstractions;

namespace GothicLockpicker.App.Tests;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "GothicLockpicker.App.Tests", Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_dir, "settings.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Missing_file_yields_defaults()
    {
        var settings = SettingsService.Load(FilePath);
        Assert.Equal(OperatingMode.Manual, settings.Mode);
        Assert.Equal(KeyBindingSet.Default, settings.Bindings);
        Assert.Equal("GeForceNOW;Gothic*", settings.GameProcessPattern);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void Round_trip_preserves_all_values()
    {
        var original = new AppSettings
        {
            Mode = OperatingMode.Auto,
            Bindings = KeyBindingSet.Default with { MoveLeft = new KeyBinding("Left Arrow", 0x4B, true), ResetLock = new KeyBinding("T", 0x14) },
            StartHotkey = new HotkeyBinding(0x77, HotkeyModifiers.Control | HotkeyModifiers.Shift, "Ctrl+Shift+F8"),
            AbortHotkey = new HotkeyBinding(0x79, HotkeyModifiers.None, "F10"),
            KeyHoldMs = 55,
            MoveDelayMs = 250,
            StableReadTimeoutMs = 3000,
            StableReadIntervalMs = 80,
            GameProcessPattern = "GeForceNOW",
            CloudStreaming = false,
            Language = "pl",
            ShowDebugOverlay = true,
            AutoPollIntervalMs = 300,
            AutoStableFrames = 5,
            MaxReplans = 7,
            VisionProfilePath = @"C:\profiles\custom.json",
            FirstRunWarningAccepted = true,
            SaveFailureSnapshots = false,
        };

        SettingsService.Save(FilePath, original);
        var json = File.ReadAllText(FilePath);
        Assert.Contains("\"Mode\": \"Auto\"", json); // enums as strings, indented
        Assert.Contains("\"Modifiers\": \"Control, Shift\"", json);

        var loaded = SettingsService.Load(FilePath);
        Assert.Equal(original.Mode, loaded.Mode);
        Assert.Equal(original.Bindings, loaded.Bindings);
        Assert.Equal(original.StartHotkey, loaded.StartHotkey);
        Assert.Equal(original.AbortHotkey, loaded.AbortHotkey);
        Assert.Equal(original.KeyHoldMs, loaded.KeyHoldMs);
        Assert.Equal(original.MoveDelayMs, loaded.MoveDelayMs);
        Assert.Equal(original.StableReadTimeoutMs, loaded.StableReadTimeoutMs);
        Assert.Equal(original.StableReadIntervalMs, loaded.StableReadIntervalMs);
        Assert.Equal(original.GameProcessPattern, loaded.GameProcessPattern);
        Assert.Equal(original.CloudStreaming, loaded.CloudStreaming);
        Assert.Equal(original.Language, loaded.Language);
        Assert.Equal(original.ShowDebugOverlay, loaded.ShowDebugOverlay);
        Assert.Equal(original.AutoPollIntervalMs, loaded.AutoPollIntervalMs);
        Assert.Equal(original.AutoStableFrames, loaded.AutoStableFrames);
        Assert.Equal(original.MaxReplans, loaded.MaxReplans);
        Assert.Equal(original.VisionProfilePath, loaded.VisionProfilePath);
        Assert.Equal(original.FirstRunWarningAccepted, loaded.FirstRunWarningAccepted);
        Assert.Equal(original.SaveFailureSnapshots, loaded.SaveFailureSnapshots);
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"Mode\": \"Teleport\"}")]
    [InlineData("[1, 2, 3]")]
    public void Corrupt_file_yields_defaults_and_is_backed_up(string content)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, content);

        var settings = SettingsService.Load(FilePath);

        Assert.Equal(new AppSettings().Mode, settings.Mode);
        Assert.Equal(KeyBindingSet.Default, settings.Bindings);
        Assert.True(File.Exists(FilePath + ".corrupt"));
    }

    [Fact]
    public void Partial_and_invalid_values_are_repaired()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """
            {
              // comments and trailing commas are tolerated
              "mode": "Auto",
              "Bindings": { "SelectUp": null, "MoveLeft": { "DisplayName": "J", "ScanCode": 36 } },
              "StartHotkey": null,
              "KeyHoldMs": -5,
              "GameProcessPattern": "  ",
              "Language": "DE",
            }
            """);

        var s = SettingsService.Load(FilePath);

        Assert.Equal(OperatingMode.Auto, s.Mode);
        Assert.Equal(KeyBindingSet.Default.SelectUp, s.Bindings.SelectUp);
        Assert.Equal(new KeyBinding("J", 36), s.Bindings.MoveLeft);
        Assert.Equal(KeyBindingSet.Default.MoveRight, s.Bindings.MoveRight);
        Assert.Equal(HotkeyBinding.DefaultStart, s.StartHotkey);
        Assert.Equal(HotkeyBinding.DefaultAbort, s.AbortHotkey);
        Assert.Equal(1, s.KeyHoldMs);
        Assert.Equal("GeForceNOW;Gothic*", s.GameProcessPattern);
        Assert.Equal("auto", s.Language);
        Assert.False(File.Exists(FilePath + ".corrupt"));
    }

    [Fact]
    public void Changes_are_saved_debounced_and_on_dispose()
    {
        using (var service = new SettingsService(FilePath, debounce: TimeSpan.FromHours(1)))
        {
            var changed = 0;
            service.Changed += (_, _) => changed++;
            service.Settings.MaxReplans = 9;
            service.NotifyChanged();
            Assert.Equal(1, changed);
            Assert.False(File.Exists(FilePath)); // debounce not elapsed yet
        }

        Assert.Equal(9, SettingsService.Load(FilePath).MaxReplans);
    }

    [Fact]
    public async Task Debounced_save_writes_after_the_delay()
    {
        using var service = new SettingsService(FilePath, debounce: TimeSpan.FromMilliseconds(50));
        service.Settings.Mode = OperatingMode.Auto;
        service.NotifyChanged();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(FilePath) && DateTime.UtcNow < deadline) await Task.Delay(20);

        Assert.Equal(OperatingMode.Auto, SettingsService.Load(FilePath).Mode);
    }
}
