using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input;
using GothicLockpicker.Input.Native;

namespace GothicLockpicker.Input.Tests;

public class KeyNameMapTests
{
    private readonly KeyNameMap _map = KeyNameMap.Default;

    [Theory]
    [InlineData("W", 0x11, false)]
    [InlineData("A", 0x1E, false)]
    [InlineData("S", 0x1F, false)]
    [InlineData("D", 0x20, false)]
    [InlineData("R", 0x13, false)]
    [InlineData("E", 0x12, false)]
    [InlineData("Q", 0x10, false)]
    [InlineData("Z", 0x2C, false)]
    [InlineData("Y", 0x15, false)]
    [InlineData("M", 0x32, false)]
    [InlineData("w", 0x11, false)]
    [InlineData("1", 0x02, false)]
    [InlineData("9", 0x0A, false)]
    [InlineData("0", 0x0B, false)]
    [InlineData("Space", 0x39, false)]
    [InlineData("space bar", 0x39, false)]
    [InlineData("Spacja", 0x39, false)]
    [InlineData("Leertaste", 0x39, false)]
    [InlineData("Enter", 0x1C, false)]
    [InlineData("Return", 0x1C, false)]
    [InlineData("Eingabe", 0x1C, false)]
    [InlineData("Esc", 0x01, false)]
    [InlineData("ESCAPE", 0x01, false)]
    [InlineData("Tab", 0x0F, false)]
    [InlineData("Backspace", 0x0E, false)]
    [InlineData("Shift", 0x2A, false)]
    [InlineData("LShift", 0x2A, false)]
    [InlineData("RShift", 0x36, false)]
    [InlineData("Ctrl", 0x1D, false)]
    [InlineData("Control", 0x1D, false)]
    [InlineData("Strg", 0x1D, false)]
    [InlineData("Right Ctrl", 0x1D, true)]
    [InlineData("Alt", 0x38, false)]
    [InlineData("AltGr", 0x38, true)]
    [InlineData("Insert", 0x52, true)]
    [InlineData("Delete", 0x53, true)]
    [InlineData("Del", 0x53, true)]
    [InlineData("Entf", 0x53, true)]
    [InlineData("Home", 0x47, true)]
    [InlineData("Pos1", 0x47, true)]
    [InlineData("End", 0x4F, true)]
    [InlineData("Ende", 0x4F, true)]
    [InlineData("PageUp", 0x49, true)]
    [InlineData("PgUp", 0x49, true)]
    [InlineData("Page Up", 0x49, true)]
    [InlineData("Bild↑", 0x49, true)]
    [InlineData("PageDown", 0x51, true)]
    [InlineData("PgDn", 0x51, true)]
    [InlineData("F1", 0x3B, false)]
    [InlineData("F5", 0x3F, false)]
    [InlineData("F10", 0x44, false)]
    [InlineData("F11", 0x57, false)]
    [InlineData("F12", 0x58, false)]
    [InlineData("F13", 0x64, false)]
    [InlineData("F23", 0x6E, false)]
    [InlineData("F24", 0x76, false)]
    [InlineData("-", 0x0C, false)]
    [InlineData("=", 0x0D, false)]
    [InlineData("[", 0x1A, false)]
    [InlineData("]", 0x1B, false)]
    [InlineData(";", 0x27, false)]
    [InlineData("'", 0x28, false)]
    [InlineData(",", 0x33, false)]
    [InlineData(".", 0x34, false)]
    [InlineData("/", 0x35, false)]
    [InlineData("\\", 0x2B, false)]
    [InlineData("`", 0x29, false)]
    [InlineData("Tilde", 0x29, false)]
    [InlineData("Num 4", 0x4B, false)]
    [InlineData("Numpad 4", 0x4B, false)]
    [InlineData("Num4", 0x4B, false)]
    [InlineData("NUMPAD8", 0x48, false)]
    [InlineData("Num-4", 0x4B, false)]
    [InlineData("Num 0", 0x52, false)]
    [InlineData("Num -", 0x4A, false)]
    [InlineData("Num +", 0x4E, false)]
    [InlineData("Num *", 0x37, false)]
    [InlineData("Num /", 0x35, true)]
    [InlineData("Num .", 0x53, false)]
    [InlineData("Numpad Enter", 0x1C, true)]
    public void Resolves_known_names(string name, int scan, bool extended)
    {
        Assert.True(_map.TryResolve(name, out var b), name);
        Assert.Equal((ushort)scan, b.ScanCode);
        Assert.Equal(extended, b.Extended);
    }

    [Theory]
    [InlineData("Left")]
    [InlineData("left arrow")]
    [InlineData("LeftArrow")]
    [InlineData("Left_Arrow")]
    [InlineData("Left-Arrow")]
    [InlineData("←")]
    [InlineData("◀")]
    [InlineData("Lewo")]
    [InlineData("Strzałka w lewo")]
    [InlineData("STRZAŁKA W LEWO")]
    [InlineData("Strzalka w lewo")]
    [InlineData("Links")]
    [InlineData("[←]")]
    public void Resolves_left_arrow_aliases(string name) => AssertKey(name, 0x4B, true);

    [Theory]
    [InlineData("Right")]
    [InlineData("Right Arrow")]
    [InlineData("→")]
    [InlineData("Prawo")]
    [InlineData("Strzałka w prawo")]
    [InlineData("Rechts")]
    public void Resolves_right_arrow_aliases(string name) => AssertKey(name, 0x4D, true);

    [Theory]
    [InlineData("Up")]
    [InlineData("UpArrow")]
    [InlineData("↑")]
    [InlineData("Góra")]
    [InlineData("Strzałka w górę")]
    [InlineData("Strzalka w gore")]
    [InlineData("Oben")]
    public void Resolves_up_arrow_aliases(string name) => AssertKey(name, 0x48, true);

    [Theory]
    [InlineData("Down")]
    [InlineData("Down Arrow")]
    [InlineData("↓")]
    [InlineData("Dół")]
    [InlineData("Strzałka w dół")]
    [InlineData("Unten")]
    public void Resolves_down_arrow_aliases(string name) => AssertKey(name, 0x50, true);

    [Theory]
    [InlineData("[W]", 0x11)]
    [InlineData("(A)", 0x1E)]
    [InlineData("W:", 0x11)]
    [InlineData("  S  ", 0x1F)]
    [InlineData("<D>", 0x20)]
    [InlineData("\"R\"", 0x13)]
    [InlineData("[W]:", 0x11)]
    [InlineData("[Space]", 0x39)]
    [InlineData("(Enter).", 0x1C)]
    [InlineData("{E}", 0x12)]
    [InlineData("Ｗ", 0x11)] // full-width
    [InlineData("[[]", 0x1A)]
    [InlineData("(;)", 0x27)]
    public void Strips_ocr_wrappers(string token, int scan) => AssertKey(token, scan, extended: null);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]")]
    [InlineData("Foo")]
    [InlineData("WW")]
    [InlineData("F25")]
    [InlineData("F0")]
    [InlineData("Num 10")]
    [InlineData("Next")]
    [InlineData("Ö")]
    [InlineData("()")]
    [InlineData("§")]
    public void Unknown_names_are_rejected(string name) => Assert.False(_map.TryResolve(name, out _));

    [Fact]
    public void Null_is_rejected() => Assert.False(_map.TryResolve(null!, out _));

    [Fact]
    public void Ocr_lookalikes_are_not_swapped()
    {
        // Strict by design: "0" and "O" are different keys.
        AssertKey("0", 0x0B, false);
        AssertKey("O", 0x18, false);
        AssertKey("1", 0x02, false);
        AssertKey("I", 0x17, false);
        AssertKey("l", 0x26, false); // lower-case L is L
        AssertKey("5", 0x06, false);
        AssertKey("S", 0x1F, false);
    }

    [Fact]
    public void Canonical_display_names()
    {
        Assert.Equal("Left Arrow", _map.Resolve("←").DisplayName);
        Assert.Equal("W", _map.Resolve("[w]").DisplayName);
        Assert.Equal("Space", _map.Resolve("Spacja").DisplayName);
        Assert.Equal("Num 4", _map.Resolve("numpad 4").DisplayName);
    }

    [Fact]
    public void Default_bindings_match_table()
    {
        var d = KeyBindingSet.Default;
        foreach (var b in new[] { d.SelectUp, d.SelectDown, d.MoveLeft, d.MoveRight, d.ResetLock })
            Assert.Equal(b, _map.Resolve(b.DisplayName));
    }

    [Fact]
    public void Table_is_consistent()
    {
        // Static construction throws on duplicate aliases; touching it is the check.
        Assert.NotEmpty(KeyNameMap.CanonicalNames);
        foreach (var name in KeyNameMap.CanonicalNames)
            Assert.True(_map.TryResolve(name, out var b), name);
    }

    [Fact]
    public void Layout_aware_resolution_matches_layout()
    {
        var map = new KeyNameMap(useActiveKeyboardLayout: true);
        Assert.True(map.TryResolve("F5", out var f5));
        Assert.Equal(0x3F, f5.ScanCode);
        Assert.True(map.TryResolve("Left", out var left));
        Assert.Equal(0x4B, left.ScanCode);
        Assert.True(left.Extended);

        // Letter scan code must equal what the current layout uses for that letter's VK.
        Assert.True(map.TryResolve("W", out var w));
        var expected = NativeMethods.MapVirtualKeyEx('W', NativeMethods.MAPVK_VK_TO_VSC, NativeMethods.GetKeyboardLayout(0));
        if (expected != 0)
            Assert.Equal((ushort)expected, w.ScanCode);
    }

    private void AssertKey(string name, int scan, bool? extended)
    {
        Assert.True(_map.TryResolve(name, out var b), $"'{name}' not resolved");
        Assert.Equal((ushort)scan, b.ScanCode);
        if (extended is not null)
            Assert.Equal(extended.Value, b.Extended);
    }
}
