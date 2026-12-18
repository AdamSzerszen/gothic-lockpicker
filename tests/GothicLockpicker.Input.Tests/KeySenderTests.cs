using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input.Native;

namespace GothicLockpicker.Input.Tests;

public class KeySenderTests
{
    private static readonly KeyBinding W = new("W", 0x11);
    private static readonly KeyBinding Left = new("Left Arrow", 0x4B, true);

    [Fact]
    public async Task Press_sends_scan_code_down_and_up()
    {
        var raw = new FakeRawInputSender();
        var sender = new KeySender(raw);

        await sender.PressAsync(W, 1, CancellationToken.None);

        Assert.Equal(2, raw.Events.Count);
        Assert.Equal(0x11, raw.Events[0].wScan);
        Assert.Equal(0, raw.Events[0].wVk);
        Assert.Equal(NativeMethods.KEYEVENTF_SCANCODE, raw.Events[0].dwFlags);
        Assert.Equal(NativeMethods.KEYEVENTF_SCANCODE | NativeMethods.KEYEVENTF_KEYUP, raw.Events[1].dwFlags);
        Assert.Equal(KeySender.InjectionMarker, raw.Events[0].dwExtraInfo);
    }

    [Fact]
    public async Task Extended_flag_for_arrows()
    {
        var raw = new FakeRawInputSender();
        await new KeySender(raw).PressAsync(Left, 0, CancellationToken.None);

        Assert.All(raw.Events, e => Assert.NotEqual(0u, e.dwFlags & NativeMethods.KEYEVENTF_EXTENDEDKEY));
        Assert.Equal(0x4B, raw.Events[0].wScan);
    }

    [Fact]
    public async Task Key_is_released_when_cancelled_during_hold()
    {
        var raw = new FakeRawInputSender();
        var sender = new KeySender(raw);
        using var cts = new CancellationTokenSource();

        var task = sender.PressAsync(W, 10_000, cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(2, raw.Events.Count);
        Assert.NotEqual(0u, raw.Events[1].dwFlags & NativeMethods.KEYEVENTF_KEYUP);
    }

    [Fact]
    public async Task Already_cancelled_sends_nothing()
    {
        var raw = new FakeRawInputSender();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new KeySender(raw).PressAsync(W, 10, new CancellationToken(true)));
        Assert.Empty(raw.Events);
    }

    [Fact]
    public void Access_denied_throws_input_blocked()
    {
        var raw = new FakeRawInputSender { Behavior = _ => (0, NativeMethods.ERROR_ACCESS_DENIED) };
        var ex = Assert.Throws<InputBlockedException>(() => new KeySender(raw).KeyDown(W));
        Assert.Equal(5, ex.Win32Error);
        Assert.Contains("administrator", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Other_failure_throws_descriptive_exception()
    {
        var raw = new FakeRawInputSender { Behavior = _ => (0, NativeMethods.ERROR_INVALID_PARAMETER) };
        var ex = Assert.Throws<InputSendException>(() => new KeySender(raw).KeyUp(W));
        Assert.IsNotType<InputBlockedException>(ex);
        Assert.Contains("'W'", ex.Message, StringComparison.Ordinal);
        Assert.Equal(87, ex.Win32Error);
    }

    [Fact]
    public void Zero_scan_code_is_rejected()
    {
        var raw = new FakeRawInputSender();
        Assert.Throws<ArgumentException>(() => new KeySender(raw).KeyDown(new KeyBinding("?", 0)));
        Assert.Empty(raw.Events);
    }
}
