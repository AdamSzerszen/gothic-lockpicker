using GothicLockpicker.Input.Native;

namespace GothicLockpicker.Input.Tests;

/// <summary>Records injected events instead of calling SendInput (tests must never type into real windows).</summary>
internal sealed class FakeRawInputSender : IRawInputSender
{
    public List<KEYBDINPUT> Events { get; } = new();
    public Func<int, (uint Sent, int Error)>? Behavior { get; set; }

    public uint Send(ReadOnlySpan<INPUT> inputs, out int lastError)
    {
        var call = Events.Count;
        if (Behavior is not null)
        {
            var (sent, err) = Behavior(call);
            lastError = err;
            if (sent == 0)
                return 0;
        }

        foreach (var i in inputs)
        {
            Assert.Equal(NativeMethods.INPUT_KEYBOARD, i.type);
            Events.Add(i.u.ki);
        }

        lastError = 0;
        return (uint)inputs.Length;
    }
}
