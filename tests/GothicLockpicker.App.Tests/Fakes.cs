using System.Collections.Concurrent;
using GothicLockpicker.App.Orchestration;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Session;

namespace GothicLockpicker.App.Tests;

internal sealed class FakeGame : IGameEnvironment
{
    public volatile bool Found = true;
    public volatile bool Foreground = true;
    public volatile bool Blocked;

    public bool IsGameWindowFound() => Found;
    public bool IsGameForeground() => Foreground;
    public bool IsInputLikelyBlocked() => Blocked;
}

internal sealed class FakeWatcher : IMinigameWatcher
{
    public event EventHandler<DetectionResult>? MinigameAppeared;
    public event EventHandler? MinigameClosed;

    public bool IsRunning { get; private set; }
    public int StartCount { get; private set; }
    public int StopCount { get; private set; }

    public void Start()
    {
        IsRunning = true;
        StartCount++;
    }

    public void Stop()
    {
        IsRunning = false;
        StopCount++;
    }

    public void Appear() => MinigameAppeared?.Invoke(this, new DetectionResult { MinigameVisible = true, Positions = [1, 2, 3] });
    public void Close() => MinigameClosed?.Invoke(this, EventArgs.Empty);
    public void Dispose() => Stop();
}

internal sealed class FakeHintReader(KeyHints hints) : IKeyHintReader
{
    public Task<KeyHints> ReadAsync(CancellationToken ct) => Task.FromResult(hints);
}

/// <summary>Session runner whose sessions finish only when the test completes them (or they are cancelled).</summary>
internal sealed class FakeRunner : ISessionRunner
{
    private readonly ConcurrentQueue<Pending> _pending = new();

    public sealed record Pending(KeyBindingSet Bindings, TaskCompletionSource<SessionRunResult> Completion, CancellationToken Token);

    public List<KeyBindingSet> Calls { get; } = [];
    public SemaphoreSlim Started { get; } = new(0);

    public Task<SessionRunResult> RunAsync(KeyBindingSet bindings, Action<SessionEvent> progress, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<SessionRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() => tcs.TrySetResult(new SessionRunResult(Result(SessionOutcome.Aborted))));
        lock (Calls) Calls.Add(bindings);
        _pending.Enqueue(new Pending(bindings, tcs, ct));
        progress(new SessionEvent(SessionPhase.Reading, "Reading the lock.", null, null, [], 0));
        Started.Release();
        return tcs.Task;
    }

    public int CallCount { get { lock (Calls) return Calls.Count; } }

    public async Task WaitStartedAsync()
    {
        if (!await Started.WaitAsync(TimeSpan.FromSeconds(5))) throw new TimeoutException("Session was not started.");
    }

    /// <summary>Completes the oldest pending session.</summary>
    public void Complete(SessionRunResult result)
    {
        if (!_pending.TryDequeue(out var p)) throw new InvalidOperationException("No pending session.");
        p.Completion.TrySetResult(result);
    }

    public static SessionResult Result(SessionOutcome outcome) => new(outcome, outcome.ToString(), null, 7, TimeSpan.FromSeconds(1));
}

internal sealed class FakeSnapshots : IFailureSnapshotWriter
{
    public List<SessionResult> Saved { get; } = [];

    public string? TrySave(SessionResult result)
    {
        lock (Saved) Saved.Add(result);
        return "snap";
    }
}
