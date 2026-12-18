using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace GothicLockpicker.Core.Tests;

/// <summary>ILogger that writes to the xUnit test output (shown for failing tests / detailed verbosity).</summary>
internal sealed class TestLogger(ITestOutputHelper output, LogLevel minLevel = LogLevel.Debug) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        try
        {
            output.WriteLine($"[{logLevel.ToString()[..4]}] {formatter(state, exception)}{(exception is null ? "" : " " + exception)}");
        }
        catch (InvalidOperationException)
        {
            // Output helper not active (test finished).
        }
    }
}
