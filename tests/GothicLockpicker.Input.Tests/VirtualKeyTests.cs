using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input;
using GothicLockpicker.Input.Native;

namespace GothicLockpicker.Input.Tests;

public class VirtualKeyTests
{
    private readonly KeyNameMap _map = KeyNameMap.Default;

    /// <summary>Letter positions differ between layouts (QWERTZ, AZERTY); only assert them on QWERTY-like layouts.</summary>
    private static bool IsQwertyLike =>
        NativeMethods.MapVirtualKeyEx('W', NativeMethods.MAPVK_VK_TO_VSC, NativeMethods.GetKeyboardLayout(0)) == 0x11
        && NativeMethods.MapVirtualKeyEx('A', NativeMethods.MAPVK_VK_TO_VSC, NativeMethods.GetKeyboardLayout(0)) == 0x1E
        && NativeMethods.MapVirtualKeyEx('Y', NativeMethods.MAPVK_VK_TO_VSC, NativeMethods.GetKeyboardLayout(0)) == 0x15;

    // Layout-independent keys.
    [Theory]
    [InlineData(0x20u, 0x39, false, "Space")]
    [InlineData(0x0Du, 0x1C, false, "Enter")]
    [InlineData(0x1Bu, 0x01, false, "Esc")]
    [InlineData(0x09u, 0x0F, false, "Tab")]
    [InlineData(0x70u, 0x3B, false, "F1")]
    [InlineData(0x77u, 0x42, false, "F8")]
    [InlineData(0x7Bu, 0x58, false, "F12")]
    [InlineData(0x25u, 0x4B, true, "Left Arrow")]
    [InlineData(0x27u, 0x4D, true, "Right Arrow")]
    [InlineData(0x26u, 0x48, true, "Up Arrow")]
    [InlineData(0x28u, 0x50, true, "Down Arrow")]
    [InlineData(0x2Eu, 0x53, true, "Delete")]
    [InlineData(0x24u, 0x47, true, "Home")]
    [InlineData(0xA0u, 0x2A, false, "Left Shift")]
    [InlineData(0xA3u, 0x1D, true, "Right Ctrl")]
    [InlineData(0x64u, 0x4B, false, "Num 4")]
    public void FromVirtualKey_layout_independent(uint vk, int scan, bool ext, string display)
    {
        Assert.True(_map.TryFromVirtualKey(vk, out var b));
        Assert.Equal((ushort)scan, b.ScanCode);
        Assert.Equal(ext, b.Extended);
        Assert.Equal(display, b.DisplayName);
    }

    [Theory]
    [InlineData(0x20u)]
    [InlineData(0x0Du)]
    [InlineData(0x1Bu)]
    [InlineData(0x70u)]
    [InlineData(0x7Bu)]
    [InlineData(0x25u)]
    [InlineData(0x26u)]
    [InlineData(0x27u)]
    [InlineData(0x28u)]
    [InlineData(0x2Eu)]
    public void Round_trip_layout_independent(uint vk)
    {
        var b = _map.FromVirtualKey(vk);
        Assert.Equal(vk, _map.ToVirtualKey(b));
    }

    [Theory]
    [InlineData('W', 0x11)]
    [InlineData('A', 0x1E)]
    [InlineData('S', 0x1F)]
    [InlineData('D', 0x20)]
    [InlineData('R', 0x13)]
    [InlineData('E', 0x12)]
    public void Letters_round_trip(char letter, int usScan)
    {
        var b = _map.FromVirtualKey(letter);
        Assert.Equal(letter.ToString(), b.DisplayName);
        Assert.Equal((uint)letter, _map.ToVirtualKey(b));
        if (IsQwertyLike)
            Assert.Equal((ushort)usScan, b.ScanCode);
    }

    [Fact]
    public void Letter_from_table_maps_back_to_vk_on_qwerty()
    {
        if (!IsQwertyLike)
            return; // layout-dependent; nothing to assert
        Assert.Equal((uint)'W', _map.ToVirtualKey(KeyBindingSet.Default.SelectUp));
        Assert.Equal((uint)'R', _map.ToVirtualKey(KeyBindingSet.Default.ResetLock));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x01u)] // VK_LBUTTON (mouse)
    [InlineData(0x13u)] // VK_PAUSE (E1 prefix)
    [InlineData(0xFFu)]
    public void Unmappable_virtual_keys(uint vk)
    {
        Assert.False(_map.TryFromVirtualKey(vk, out _));
        Assert.Throws<ArgumentException>(() => _map.FromVirtualKey(vk));
    }

    [Fact]
    public void Print_screen_uses_table()
    {
        Assert.True(_map.TryFromVirtualKey(0x2C, out var b));
        Assert.Equal(0x37, b.ScanCode);
        Assert.True(b.Extended);
    }
}
