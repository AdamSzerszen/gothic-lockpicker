using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using GothicLockpicker.Input.Native;

namespace GothicLockpicker.Input.Tests;

public class NativeLayoutTests
{
    [Fact]
    public void Input_struct_has_win32_size()
    {
        var expected = Environment.Is64BitProcess ? 40 : 28;
        Assert.Equal(expected, Marshal.SizeOf<INPUT>());
        Assert.Equal(expected, Unsafe.SizeOf<INPUT>());
    }

    [Fact]
    public void Union_starts_at_pointer_alignment()
    {
        Assert.Equal(IntPtr.Size, (int)Marshal.OffsetOf<INPUT>(nameof(INPUT.u)));
    }

    [Fact]
    public void Keybdinput_layout()
    {
        Assert.Equal(Environment.Is64BitProcess ? 24 : 16, Marshal.SizeOf<KEYBDINPUT>());
        Assert.Equal(2, (int)Marshal.OffsetOf<KEYBDINPUT>(nameof(KEYBDINPUT.wScan)));
        Assert.Equal(4, (int)Marshal.OffsetOf<KEYBDINPUT>(nameof(KEYBDINPUT.dwFlags)));
    }

    [Fact]
    public void Msg_struct_size()
    {
        Assert.Equal(Environment.Is64BitProcess ? 48 : 28 + 4, Marshal.SizeOf<MSG>());
    }
}
