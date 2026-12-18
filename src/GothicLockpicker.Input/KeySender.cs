using System.Runtime.InteropServices;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input.Native;
using Microsoft.Extensions.Logging;

namespace GothicLockpicker.Input;

/// <summary>Low-level injection seam; the real implementation calls SendInput. Replaced by a fake in tests.</summary>
internal interface IRawInputSender
{
    /// <summary>Injects the events; returns the number of events inserted and the Win32 last error.</summary>
    uint Send(ReadOnlySpan<INPUT> inputs, out int lastError);
}

internal sealed class SendInputSender : IRawInputSender
{
    public static SendInputSender Instance { get; } = new();

    public unsafe uint Send(ReadOnlySpan<INPUT> inputs, out int lastError)
    {
        fixed (INPUT* p = inputs)
        {
            var sent = NativeMethods.SendInput((uint)inputs.Length, p, Marshal.SizeOf<INPUT>());
            lastError = sent == (uint)inputs.Length ? 0 : NativeMethods.LastError;
            return sent;
        }
    }
}

/// <summary>
/// Sends physical key presses via SendInput using hardware scan codes (KEYEVENTF_SCANCODE).
/// Unreal Engine reads raw/scan-code input and frequently ignores VK-only injected events.
/// </summary>
public sealed class KeySender
{
    /// <summary>Value placed in dwExtraInfo so our own injected events can be recognised (e.g. by hooks): "GLKP".</summary>
    public const nint InjectionMarker = 0x474C4B50;

    private readonly IRawInputSender _raw;
    private readonly ILogger? _logger;

    public KeySender(ILogger? logger = null)
        : this(SendInputSender.Instance, logger)
    {
    }

    internal KeySender(IRawInputSender raw, ILogger? logger = null)
    {
        _raw = raw;
        _logger = logger;
    }

    /// <summary>Presses the key down (no release).</summary>
    /// <exception cref="InputBlockedException">UIPI blocked the input (game elevated, this app not).</exception>
    /// <exception cref="InputSendException">SendInput failed for another reason.</exception>
    public void KeyDown(KeyBinding key) => Send(key, keyUp: false);

    /// <summary>Releases the key.</summary>
    public void KeyUp(KeyBinding key) => Send(key, keyUp: true);

    /// <summary>
    /// Presses the key, holds it for <paramref name="holdMs"/> and releases it. The key is always released,
    /// also when <paramref name="ct"/> is cancelled during the hold (the OperationCanceledException is rethrown).
    /// </summary>
    public async Task PressAsync(KeyBinding key, int holdMs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ct.ThrowIfCancellationRequested();

        KeyDown(key);
        var released = false;
        try
        {
            if (holdMs > 0)
                await Task.Delay(holdMs, ct).ConfigureAwait(false);
            KeyUp(key);
            released = true;
        }
        finally
        {
            if (!released)
            {
                // Cancellation or failure during the hold: never leave a key stuck down.
                try
                {
                    KeyUp(key);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to release key {Key} after an interrupted press", key.DisplayName);
                }
            }
        }
    }

    internal static INPUT CreateKeyboardInput(KeyBinding key, bool keyUp)
    {
        var flags = NativeMethods.KEYEVENTF_SCANCODE;
        if (key.Extended)
            flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        if (keyUp)
            flags |= NativeMethods.KEYEVENTF_KEYUP;

        return new INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = 0, // ignored with KEYEVENTF_SCANCODE
                    wScan = key.ScanCode,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = InjectionMarker,
                },
            },
        };
    }

    private void Send(KeyBinding key, bool keyUp)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.ScanCode == 0)
            throw new ArgumentException($"Key '{key.DisplayName}' has no scan code.", nameof(key));

        Span<INPUT> inputs = [CreateKeyboardInput(key, keyUp)];
        var sent = _raw.Send(inputs, out var error);
        if (sent == (uint)inputs.Length)
        {
            _logger?.LogTrace("SendInput {Direction} {Key} (scan 0x{Scan:X2}{Ext})", keyUp ? "up" : "down",
                key.DisplayName, key.ScanCode, key.Extended ? " ext" : "");
            return;
        }

        if (error == NativeMethods.ERROR_ACCESS_DENIED)
        {
            _logger?.LogError("SendInput blocked by UIPI (access denied) for key {Key}", key.DisplayName);
            throw new InputBlockedException(error);
        }

        var message = $"SendInput failed to inject key {(keyUp ? "release" : "press")} of '{key.DisplayName}' " +
                      $"(scan 0x{key.ScanCode:X2}{(key.Extended ? ", extended" : "")}): {InputSendException.DescribeError(error)}. " +
                      "Input may be blocked by another application, a secure desktop (UAC prompt, lock screen) or anti-cheat software.";
        _logger?.LogError("{Message}", message);
        throw new InputSendException(message, error);
    }
}
