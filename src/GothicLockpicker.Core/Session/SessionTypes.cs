using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;

namespace GothicLockpicker.Core.Session;

/// <summary>Tuning of a <see cref="LockpickSession"/>.</summary>
public sealed record SessionOptions
{
    public static SessionOptions Default { get; } = new();

    /// <summary>Max re-plans after an unexpected observation (blocked move, contradiction, lock reset).
    /// Mismatches that only resolve previously uncertain links do not count.</summary>
    public int MaxReplans { get; init; } = 3;

    /// <summary>
    /// A reading that contradicts a link observed at least this many times (single plate, off by one) is treated as a
    /// misreading: the session trusts the model for that plate. 0 = always trust the screen.
    /// </summary>
    public int MinSupportToTrustModel { get; init; } = 2;

    /// <summary>Max reading corrections per session.</summary>
    public int MaxReadingCorrections { get; init; } = 6;

    /// <summary>Safety cap on the total number of key presses of one session.</summary>
    public int MaxKeyPresses { get; init; } = 2000;

    /// <summary>Max probe pushes per plate in one probing pass.</summary>
    public int MaxProbeMovesPerPlate { get; init; } = 6;

    /// <summary>Attempts to reach a plate selection before giving up.</summary>
    public int MaxNavigationAttempts { get; init; } = 3;

    /// <summary>Re-reads when a detection is unusable (invalid positions, plate count changed, low confidence).</summary>
    public int MaxReadRetries { get; init; } = 3;

    /// <summary>Re-reads when the minigame unexpectedly is not visible after a key press.</summary>
    public int VanishRereads { get; init; } = 2;

    /// <summary>Read the screen after changing the plate selection to verify it (only if the detection reports a selection).</summary>
    public bool VerifySelection { get; init; } = true;

    /// <summary>Known SelectUp index delta (+1/-1); null = calibrate at session start.</summary>
    public int? SelectUpDelta { get; init; }

    /// <summary>
    /// Known pin index change of the moved plate caused by the MoveRight key (+1/-1); null = calibrate at session start.
    /// <see cref="Model.Move"/> directions are in pin-index space; the session maps them to keys with this value.
    /// </summary>
    public int? MoveRightDelta { get; init; }

    /// <summary>
    /// Assumed MoveRight pin index change until calibrated (+1/-1). Decides which key is tried first on a plate at its
    /// edge (the inward one), so a correct guess avoids straining the pick. The real game is -1 (see <see cref="FromSettings"/>).
    /// </summary>
    public int MoveRightDeltaGuess { get; init; } = 1;

    /// <summary>Known wrap-around behaviour of the selection; null = detect if observable, else assume no wrap.</summary>
    public bool? SelectionWraps { get; init; }

    /// <summary>Solver penalty (in key presses) for a move with partially unknown links.</summary>
    public int UncertainMovePenalty { get; init; } = 3;

    /// <summary>Detections below this confidence are re-read (0 = accept all).</summary>
    public double MinConfidence { get; init; }

    /// <summary>
    /// After a press, poll single frames until the effect is visible (positions / selection changed) or this many ms passed
    /// ("no effect": blocked move or lost input). Needed with input or streaming latency (GeForce NOW): a stable reading
    /// right after a press can still show the old state. 0 = do not wait (instant simulator).
    /// </summary>
    public int EffectTimeoutMs { get; init; }

    /// <summary>Interval between frames while waiting for an effect.</summary>
    public int EffectPollIntervalMs { get; init; } = 30;

    /// <summary>Minimum time after a move / ResetLock press before the stable reading (plate slide animation).</summary>
    public int MoveSettleMs { get; init; }

    /// <summary>Minimum time after a selection press before the stable reading.</summary>
    public int SelectSettleMs { get; init; }

    /// <summary>
    /// Minimum time between the FIRST visible change after a move and the stable reading. With streaming latency the change
    /// shows up late, and the slide animation (~0.35 s) only starts then; plates further back may still be between holes.
    /// </summary>
    public int PostEffectSettleMs { get; init; }

    /// <summary>Minimum time after a ResetLock press (and after its first visible change) - plates slide several holes.</summary>
    public int ResetSettleMs { get; init; }

    /// <summary>
    /// Game behaviour when a pick breaks: the selection highlight disappears for a few seconds, then the FRONT plate is
    /// selected. True = use that as evidence of a break (the lockpick counter is not always readable).
    /// </summary>
    public bool BreakMovesSelectionToFront { get; init; }

    /// <summary>
    /// How long to wait for the selection highlight to come back after it disappeared (pick break animation, ~3.4 s in the
    /// game). Keys pressed meanwhile would hit the wrong plate. 0 = do not wait.
    /// </summary>
    public int SelectionReturnTimeoutMs { get; init; }

    /// <summary>
    /// Extra wait after a pick break once the highlight is back. The game still swallows keys for a moment (live logs: the
    /// first move press after both observed breaks had no effect).
    /// </summary>
    public int AfterBreakSettleMs { get; init; }

    /// <summary>
    /// Assume that Left and Right presses of a plate have exactly opposite effects (true for every lock seen in the game), so
    /// one probe per plate is enough. Dropped for the rest of the session when an observation contradicts it.
    /// </summary>
    public bool AssumeMirroredLinks { get; init; }

    /// <summary>What the game is known to do when a linked plate would pass its edge; Unknown = learn it.</summary>
    public Probing.EdgeBehavior KnownEdgeBehavior { get; init; } = Probing.EdgeBehavior.Unknown;

    /// <summary>Use the ResetLock key to return to the initial layout when no safe way forward exists from the current state.</summary>
    public bool UseResetLock { get; init; } = true;

    /// <summary>Max ResetLock presses per session.</summary>
    public int MaxLockResets { get; init; } = 3;

    /// <summary>Knowledge about locks from earlier sessions (read at the start, updated while learning); null = none.</summary>
    public Memory.ILockMemory? Memory { get; init; }

    /// <summary>Optional prior knowledge of the links (e.g. from the Lab tool); cloned, refined by observations.</summary>
    public LinkModel? InitialLinks { get; init; }

    /// <summary>
    /// Options for the real game. With <see cref="AppSettings.CloudStreaming"/> (GeForce NOW etc.) the waits are longer:
    /// 600 ms settle after moves (and 500 ms after the first visible change), 300 ms after selection changes,
    /// 1.5 s after ResetLock, 1.5 s effect timeout.
    /// </summary>
    public static SessionOptions FromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var poll = Math.Max(10, settings.StableReadIntervalMs);
        var options = settings.CloudStreaming
            ? new SessionOptions
            {
                MaxReplans = Math.Max(0, settings.MaxReplans),
                // Gothic Remake: the keys slide the plate under the fixed pin, so D lowers the pin index. Still calibrated.
                MoveRightDeltaGuess = -1,
                MoveSettleMs = Math.Max(600, settings.MoveDelayMs),
                SelectSettleMs = 300,
                PostEffectSettleMs = 500,
                ResetSettleMs = 1500,
                EffectTimeoutMs = 1500,
                EffectPollIntervalMs = poll,
            }
            : new SessionOptions
            {
                MaxReplans = Math.Max(0, settings.MaxReplans),
                // Gothic Remake: the keys slide the plate under the fixed pin, so D lowers the pin index. Still calibrated.
                MoveRightDeltaGuess = -1,
                MoveSettleMs = Math.Max(0, settings.MoveDelayMs),
                SelectSettleMs = Math.Max(0, settings.MoveDelayMs / 2),
                PostEffectSettleMs = 400,
                ResetSettleMs = 1000,
                EffectTimeoutMs = 1000,
                EffectPollIntervalMs = poll,
            };
        return options with
        {
            BreakMovesSelectionToFront = true,
            SelectionReturnTimeoutMs = 6000,
            AfterBreakSettleMs = 700,
            AssumeMirroredLinks = true,
            KnownEdgeBehavior = Probing.EdgeBehavior.Blocks,
        };
    }
}

public enum SessionOutcome
{
    Solved,
    NotVisible,
    Unsolvable,
    Aborted,
    GameNotFocused,
    Failed,
    /// <summary>The lockpick counter reached 0 (or the minigame closed when the last pick broke).</summary>
    OutOfLockpicks,
}

/// <summary>Final result of <see cref="LockpickSession.RunAsync"/>.</summary>
public sealed record SessionResult(
    SessionOutcome Outcome,
    string Message,
    LinkModel? LearnedLinks,
    int KeyPresses,
    TimeSpan Duration)
{
    /// <summary>Number of counted re-plans.</summary>
    public int Replans { get; init; }
    public LockState? InitialState { get; init; }
    public LockState? FinalState { get; init; }
    public NavigationModel? Navigation { get; init; }
    /// <summary>Picks that broke during the session (from the lockpick counter; 0 when the counter is not detected).</summary>
    public int PicksBroken { get; init; }
    /// <summary>Last lockpick count read from the screen, or null if never detected.</summary>
    public int? LockpicksRemaining { get; init; }
    /// <summary>Observed behaviour when a linked plate is pushed past an edge.</summary>
    public Probing.EdgeBehavior EdgeBehavior { get; init; }

    public bool IsSuccess => Outcome == SessionOutcome.Solved;

    public override string ToString() => $"{Outcome}: {Message} ({KeyPresses} presses, {Duration.TotalSeconds:0.0}s)";
}

public enum SessionPhase
{
    Reading,
    CalibratingNavigation,
    Probing,
    Solving,
    Executing,
    Replanning,
    Done,
}

/// <summary>Progress notification for the UI.</summary>
/// <param name="Phase">Current phase.</param>
/// <param name="Message">Human readable status.</param>
/// <param name="Detection">Latest detection, if any.</param>
/// <param name="Links">Snapshot of the learned links, if any.</param>
/// <param name="RemainingPlan">Moves still to execute (empty outside the Executing phase).</param>
/// <param name="KeyPresses">Key presses so far.</param>
public sealed record SessionEvent(
    SessionPhase Phase,
    string Message,
    DetectionResult? Detection,
    LinkModel? Links,
    IReadOnlyList<Move> RemainingPlan,
    int KeyPresses)
{
    /// <summary>Set on the final <see cref="SessionPhase.Done"/> event.</summary>
    public SessionResult? Result { get; init; }
}
