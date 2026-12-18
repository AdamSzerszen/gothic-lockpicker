using GothicLockpicker.Core.Abstractions;

namespace GothicLockpicker.Input.Tests;

public class GlobalHotkeyManagerTests
{
    // Unusual combination, very unlikely to be taken by another application.
    private static readonly HotkeyBinding Unusual =
        new(0x87, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, "Ctrl+Alt+Shift+F24");

    private static readonly HotkeyBinding Unusual2 =
        new(0x86, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, "Ctrl+Alt+Shift+F23");

    [Fact]
    public void Register_unregister_and_dispose()
    {
        using var mgr = new GlobalHotkeyManager();

        Assert.True(mgr.TryRegister("test", Unusual, out var error), error);
        Assert.Null(error);
        Assert.Contains("test", mgr.RegisteredNames);

        // Re-registering the same name with the same combination is fine.
        Assert.True(mgr.TryRegister("test", Unusual, out error), error);

        // Re-binding the same name to another combination.
        Assert.True(mgr.TryRegister("test", Unusual2, out error), error);

        mgr.Unregister("test");
        Assert.Empty(mgr.RegisteredNames);
        mgr.Unregister("does-not-exist");
    }

    [Fact]
    public void Conflict_is_reported_as_error()
    {
        using var first = new GlobalHotkeyManager();
        using var second = new GlobalHotkeyManager();

        Assert.True(first.TryRegister("a", Unusual, out var error), error);
        Assert.False(second.TryRegister("b", Unusual, out error));
        Assert.NotNull(error);
        Assert.Contains("already in use", error, StringComparison.OrdinalIgnoreCase);

        // Two names in one manager cannot share a combination either.
        Assert.False(first.TryRegister("c", Unusual, out error));
        Assert.NotNull(error);
        Assert.Contains("a", first.RegisteredNames);
    }

    [Fact]
    public void Failed_rebind_keeps_previous_binding()
    {
        using var other = new GlobalHotkeyManager();
        using var mgr = new GlobalHotkeyManager();

        Assert.True(other.TryRegister("x", Unusual2, out var error), error);
        Assert.True(mgr.TryRegister("start", Unusual, out error), error);
        Assert.False(mgr.TryRegister("start", Unusual2, out _));
        Assert.Contains("start", mgr.RegisteredNames);

        // The restored registration still owns Unusual: another manager cannot take it.
        Assert.False(other.TryRegister("y", Unusual, out _));
    }

    [Fact]
    public void Dispose_releases_registrations()
    {
        var mgr = new GlobalHotkeyManager();
        Assert.True(mgr.TryRegister("a", Unusual, out var error), error);
        mgr.UnregisterAll();
        Assert.True(mgr.TryRegister("a", Unusual, out error), error);
        mgr.Dispose();
        mgr.Dispose(); // idempotent

        using var again = new GlobalHotkeyManager();
        Assert.True(again.TryRegister("a", Unusual, out error), error);

        Assert.Throws<ObjectDisposedException>(() => mgr.TryRegister("b", Unusual2, out _));
    }

    [Fact]
    public void Invalid_key_is_reported()
    {
        using var mgr = new GlobalHotkeyManager();
        Assert.False(mgr.TryRegister("bad", new HotkeyBinding(0, HotkeyModifiers.None, "?"), out var error));
        Assert.NotNull(error);
    }
}
