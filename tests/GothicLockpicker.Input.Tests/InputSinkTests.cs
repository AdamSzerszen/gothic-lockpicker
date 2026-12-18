using GothicLockpicker.Core.Abstractions;

namespace GothicLockpicker.Input.Tests;

public class InputSinkTests
{
    private sealed class FakeWindow(bool foreground) : IGameWindow
    {
        public bool Foreground { get; set; } = foreground;
        public nint FindWindow() => Foreground ? 1 : 0;
        public bool IsForeground() => Foreground;
    }

    [Fact]
    public async Task Throws_when_game_not_focused_and_sends_nothing()
    {
        var raw = new FakeRawInputSender();
        var sink = new InputSink(new KeySender(raw), new FakeWindow(false), () => KeyBindingSet.Default, () => 1, () => 0);

        await Assert.ThrowsAsync<GameNotFocusedException>(() => sink.PressAsync(GameKey.MoveLeft, CancellationToken.None));
        Assert.Empty(raw.Events);
    }

    [Fact]
    public async Task Presses_bound_key_from_current_bindings()
    {
        var raw = new FakeRawInputSender();
        var bindings = KeyBindingSet.Default;
        var sink = new InputSink(new KeySender(raw), new FakeWindow(true), () => bindings, () => 0, () => 0);

        await sink.PressAsync(GameKey.MoveLeft, CancellationToken.None);
        Assert.Equal(0x1E, raw.Events[0].wScan); // A

        bindings = bindings.With(GameKey.MoveLeft, new KeyBinding("Left Arrow", 0x4B, true));
        await sink.PressAsync(GameKey.MoveLeft, CancellationToken.None);
        Assert.Equal(0x4B, raw.Events[2].wScan);
        Assert.Equal(4, raw.Events.Count);
    }

    [Fact]
    public async Task Waits_after_press()
    {
        var raw = new FakeRawInputSender();
        var sink = new InputSink(new KeySender(raw), new FakeWindow(true), () => KeyBindingSet.Default, () => 0, () => 150);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await sink.PressAsync(GameKey.ResetLock, CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds >= 120, $"elapsed {sw.ElapsedMilliseconds} ms");
        Assert.Equal(0x13, raw.Events[0].wScan); // R
    }
}
