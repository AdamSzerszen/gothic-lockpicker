using System.ComponentModel;

namespace GothicLockpicker.Input;

/// <summary>SendInput failed (returned fewer events than requested).</summary>
public class InputSendException : InvalidOperationException
{
    public InputSendException(string message, int win32Error)
        : base(message)
    {
        Win32Error = win32Error;
    }

    /// <summary>Win32 error code reported after the failed SendInput call (0 = none).</summary>
    public int Win32Error { get; }

    internal static string DescribeError(int error) =>
        error == 0 ? "no error code" : $"Win32 error {error}: {new Win32Exception(error).Message}";
}

/// <summary>
/// SendInput was rejected with ERROR_ACCESS_DENIED. This is User Interface Privilege Isolation (UIPI):
/// the foreground window belongs to a process with a higher integrity level (typically the game
/// was started "as administrator" while this application was not).
/// </summary>
public sealed class InputBlockedException : InputSendException
{
    public const string Guidance =
        "Windows blocked the simulated key press (UIPI). The game is probably running as administrator " +
        "while this application is not. Restart GothicLockpicker as administrator (or start the game without " +
        "administrator rights).";

    public InputBlockedException(int win32Error)
        : base(Guidance, win32Error)
    {
    }
}
