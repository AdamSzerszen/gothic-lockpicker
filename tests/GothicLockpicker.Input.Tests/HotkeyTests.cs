using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input;

namespace GothicLockpicker.Input.Tests;

public class HotkeyTests
{
    private readonly KeyNameMap _map = KeyNameMap.Default;

    [Theory]
    [InlineData("F8", 0x77u, HotkeyModifiers.None, "F8")]
    [InlineData("f9", 0x78u, HotkeyModifiers.None, "F9")]
    [InlineData("Ctrl+F8", 0x77u, HotkeyModifiers.Control, "Ctrl+F8")]
    [InlineData("ctrl + shift + p", 0x50u, HotkeyModifiers.Control | HotkeyModifiers.Shift, "Ctrl+Shift+P")]
    [InlineData("Shift+Ctrl+Alt+F24", 0x87u, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, "Ctrl+Alt+Shift+F24")]
    [InlineData("Strg+Alt+Entf", 0x2Eu, HotkeyModifiers.Control | HotkeyModifiers.Alt, "Ctrl+Alt+Delete")]
    [InlineData("Win+Left", 0x25u, HotkeyModifiers.Win, "Win+Left Arrow")]
    [InlineData("Control+Space", 0x20u, HotkeyModifiers.Control, "Ctrl+Space")]
    [InlineData("Alt+1", 0x31u, HotkeyModifiers.Alt, "Alt+1")]
    [InlineData("Ctrl+Num 5", 0x65u, HotkeyModifiers.Control, "Ctrl+Num 5")]
    public void Parses_hotkeys(string text, uint vk, HotkeyModifiers mods, string display)
    {
        Assert.True(_map.TryParseHotkey(text, out var hk), text);
        Assert.Equal(vk, hk.VirtualKey);
        Assert.Equal(mods, hk.Modifiers);
        Assert.Equal(display, hk.DisplayName);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Ctrl")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+Shift")]
    [InlineData("Foo+F8")]
    [InlineData("Ctrl+Foo")]
    [InlineData("F8+Ctrl")]
    public void Rejects_invalid_hotkeys(string? text) => Assert.False(_map.TryParseHotkey(text, out _));

    [Fact]
    public void Hex_virtual_key()
    {
        Assert.True(_map.TryParseHotkey("Ctrl+0x77", out var hk));
        Assert.Equal(0x77u, hk.VirtualKey);
        Assert.Equal("Ctrl+F8", hk.DisplayName);
    }

    [Fact]
    public void Display_text_from_virtual_key()
    {
        Assert.Equal("Ctrl+F8", _map.FromVirtualKey(0x77, HotkeyModifiers.Control).DisplayName);
        Assert.Equal("F9", _map.FromVirtualKey(0x78, HotkeyModifiers.None).DisplayName);
        Assert.Equal("Ctrl+Alt+Shift+Win+F24",
            _map.FromVirtualKey(0x87, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Win).DisplayName);
        Assert.Equal("Alt+W", _map.FromVirtualKey('W', HotkeyModifiers.Alt).DisplayName);
    }

    [Fact]
    public void Defaults_round_trip()
    {
        foreach (var d in new[] { HotkeyBinding.DefaultStart, HotkeyBinding.DefaultAbort })
        {
            Assert.True(_map.TryParseHotkey(d.DisplayName, out var parsed));
            Assert.Equal(d, parsed);
            Assert.Equal(d.DisplayName, _map.FormatHotkey(d.VirtualKey, d.Modifiers));
        }
    }

    [Fact]
    public void Display_text_parses_back()
    {
        var hk = _map.FromVirtualKey(0x26, HotkeyModifiers.Control | HotkeyModifiers.Shift);
        Assert.True(_map.TryParseHotkey(hk.DisplayName, out var parsed));
        Assert.Equal(hk, parsed);
    }
}
