using System.Globalization;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace GothicLockpicker.App.Services;

/// <summary>One rendered log line for the Status tab.</summary>
public sealed record LogEntry(DateTimeOffset Timestamp, LogEventLevel Level, string Source, string Message)
{
    public string LevelShort => Level switch
    {
        LogEventLevel.Verbose => "VRB",
        LogEventLevel.Debug => "DBG",
        LogEventLevel.Information => "INF",
        LogEventLevel.Warning => "WRN",
        LogEventLevel.Error => "ERR",
        _ => "FTL",
    };

    public string Time => Timestamp.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}

/// <summary>Serilog sink keeping the most recent entries in memory and notifying the UI.</summary>
public sealed class InMemoryLogSink(int capacity = 1000) : ILogEventSink
{
    // ":lj" renders strings without quotes and structures as JSON (same as the file sink).
    private static readonly MessageTemplateTextFormatter Formatter = new("{Message:lj}", CultureInfo.InvariantCulture);
    private readonly object _sync = new();
    private readonly Queue<LogEntry> _entries = new();

    /// <summary>Raised on the logging thread for every entry.</summary>
    public event EventHandler<LogEntry>? EntryAdded;

    public int Capacity { get; } = capacity;

    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_sync) return _entries.ToArray();
    }

    public void Emit(LogEvent logEvent)
    {
        var source = logEvent.Properties.TryGetValue("SourceContext", out var sc) && sc is ScalarValue { Value: string s }
            ? s[(s.LastIndexOf('.') + 1)..]
            : string.Empty;
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        Formatter.Format(logEvent, writer);
        var message = writer.ToString();
        if (logEvent.Exception is { } ex) message += " | " + ex.GetType().Name + ": " + ex.Message;
        var entry = new LogEntry(logEvent.Timestamp, logEvent.Level, source, message);
        lock (_sync)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > Capacity) _entries.Dequeue();
        }
        EntryAdded?.Invoke(this, entry);
    }
}
