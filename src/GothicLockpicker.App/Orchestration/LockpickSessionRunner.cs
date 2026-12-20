using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Memory;
using GothicLockpicker.Core.Session;
using GothicLockpicker.Input;
using Microsoft.Extensions.Logging;

namespace GothicLockpicker.App.Orchestration;

/// <summary>
/// Real <see cref="ISessionRunner"/>: a <see cref="LockpickSession"/> over the shared screen reader and an
/// <see cref="InputSink"/> whose key bindings are swapped per session (settings in Manual mode, OCR in Auto mode).
/// </summary>
public sealed class LockpickSessionRunner : ISessionRunner
{
    private readonly IStateReader _reader;
    private readonly AppSettings _settings;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly InputSink _input;
    private readonly IFailureSnapshotWriter? _snapshots;
    private readonly ILockMemory? _memory;
    private KeyBindingSet _currentBindings;

    /// <summary>Max diagnostic frames (mismatches / suspect readings) saved per session.</summary>
    private const int MaxDiagnosticFrames = 6;

    public LockpickSessionRunner(IStateReader reader, KeySender sender, IGameWindow window, AppSettings settings, ILoggerFactory loggerFactory,
        IFailureSnapshotWriter? snapshots = null, ILockMemory? memory = null)
    {
        _memory = memory;
        _snapshots = snapshots;
        _reader = reader;
        _settings = settings;
        _loggerFactory = loggerFactory;
        _log = loggerFactory.CreateLogger<LockpickSessionRunner>();
        _currentBindings = settings.Bindings;
        // The session itself waits after every press (SessionOptions.MoveSettleMs / effect polling, derived from
        // MoveDelayMs), so the sink adds no extra after-press delay.
        _input = new InputSink(sender, window, () => Volatile.Read(ref _currentBindings), () => _settings.KeyHoldMs, () => 0,
            loggerFactory.CreateLogger<InputSink>());
    }

    /// <summary>Key bindings used by the input sink right now.</summary>
    public KeyBindingSet CurrentBindings => Volatile.Read(ref _currentBindings);

    public async Task<SessionRunResult> RunAsync(KeyBindingSet bindings, Action<SessionEvent> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        Volatile.Write(ref _currentBindings, bindings);
        var sink = new BlockDetectingInputSink(_input);
        var options = SessionOptions.FromSettings(_settings) with { Memory = _memory };
        var session = new LockpickSession(_reader, sink, options, _loggerFactory.CreateLogger<LockpickSession>());
        var saved = 0;
        session.Progress += (_, e) =>
        {
            // A frame of every mismatch helps to tell detector misreadings from game rules.
            if (e.Phase == SessionPhase.Replanning && _snapshots is not null && _settings.SaveFailureSnapshots && saved < MaxDiagnosticFrames
                && !e.Message.StartsWith("Resetting", StringComparison.Ordinal))
            {
                saved++;
                _snapshots.TrySaveFrame("mismatch", e.Message);
            }
            progress(e);
        };
        _log.LogInformation("Starting session (keys: up={Up} down={Down} left={Left} right={Right} reset={Reset}, cloud={Cloud}).",
            bindings.SelectUp, bindings.SelectDown, bindings.MoveLeft, bindings.MoveRight, bindings.ResetLock, _settings.CloudStreaming);
        var result = await session.RunAsync(ct).ConfigureAwait(false);
        return new SessionRunResult(result, sink.Blocked);
    }

    /// <summary>Remembers whether a press was rejected by UIPI (the session converts exceptions into a generic failure).</summary>
    private sealed class BlockDetectingInputSink(IInputSink inner) : IInputSink
    {
        public bool Blocked { get; private set; }

        public async Task PressAsync(GameKey key, CancellationToken ct)
        {
            try
            {
                await inner.PressAsync(key, ct).ConfigureAwait(false);
            }
            catch (InputBlockedException)
            {
                Blocked = true;
                throw;
            }
        }
    }
}
