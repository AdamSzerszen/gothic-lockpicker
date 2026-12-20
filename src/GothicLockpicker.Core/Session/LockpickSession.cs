using System.Diagnostics;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Memory;
using GothicLockpicker.Core.Model;
using GothicLockpicker.Core.Probing;
using GothicLockpicker.Core.Solving;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GothicLockpicker.Core.Session;

/// <summary>
/// Solves one lock end-to-end: read -> calibrate plate selection -> probe hidden links -> solve -> execute in closed loop
/// (every move is verified against the prediction; mismatches refine the model and trigger a re-plan).
/// After every key press the session waits until the screen shows an effect (input/stream latency) before trusting a reading.
/// A session instance runs once.
/// </summary>
public sealed class LockpickSession
{
    private enum PlanKind { Safe, Explore, Aggressive }

    private enum EffectKind { Move, Select, Reset }

    private sealed record Plan(IReadOnlyList<Move> Moves, PlanKind Kind)
    {
        public static Plan Nothing { get; } = new(Array.Empty<Move>(), PlanKind.Safe);
    }

    private readonly IStateReader _reader;
    private readonly IInputSink _input;
    private readonly SessionOptions _options;
    private readonly ILogger _log;
    private readonly LockSolver _solver = new();
    private readonly HashSet<(int Code, int Plate, Direction Direction)> _blocked = new();
    private readonly List<(LockState Before, LockState After, Move Move)> _history = new();
    private readonly HashSet<(int Code, int Plate, Direction Direction)> _ambiguous = new();
    private readonly List<BlockedPattern> _blockPatterns = new();
    private bool _priorInUse;

    // Lock memory. Remembered facts are kept apart from this session's own observations, so they can be dropped again.
    private readonly List<(LockState Before, Move Move)> _blocks = new();
    private readonly List<(LockState Before, LockState After, Move Move)> _recalledMoves = new();
    private readonly List<(LockState Before, Move Move)> _recalledBlocks = new();
    private readonly HashSet<string> _rejectedRecords = new();
    private string _recordId = Guid.NewGuid().ToString("N");
    private LockState? _startLayout;
    /// <summary>The remembered facts turned out to belong to another lock: probe what is unknown now before planning on.</summary>
    private bool _recallDropped;
    /// <summary>Remembered and own observations, oldest first.</summary>
    private IEnumerable<(LockState Before, LockState After, Move Move)> AllMoves => _recalledMoves.Concat(_history);
    private int _started;

    // Run state.
    private CancellationToken _ct;
    private int _presses;
    private int _replans;
    private int _plateCount;
    private int _selected = -1;
    private bool _selectionObservable;
    private NavigationModel _nav = NavigationModel.Default;
    /// <summary>Pin index change of the moved plate caused by MoveRight (+1/-1); null until calibrated.</summary>
    private int? _moveRightDelta;
    private LinkModel? _links;
    private LockState? _state;
    private LockState? _initial;
    private DetectionResult? _lastDetection;
    private IReadOnlyList<Move> _remaining = Array.Empty<Move>();
    private EdgeBehavior _edges = EdgeBehavior.Unknown;
    private int _lockResets;
    private int? _picks;
    private int _picksBroken;
    private bool? _lastPressBrokePick;
    /// <summary>The last move press was sent while another plate was selected, so its result says nothing about the intended plate.</summary>
    private bool _lastPressMisdirected;
    /// <summary>The last move press had no effect right after a pick break: probably swallowed by the game, so it is repeated.</summary>
    private bool _lastPressLost;
    private bool _firstMoveAfterBreak;
    private int _selectionWaitTimeouts;
    /// <summary>Left and Right are treated as mirror images (<see cref="SessionOptions.AssumeMirroredLinks"/>, until contradicted).</summary>
    private bool _mirror;
    private bool _resetWorks = true;
    /// <summary>Active reading correction: the screen shows <c>Seen</c> for the plate, the well-supported model says <c>Believed</c>.</summary>
    private (int Plate, int Seen, int Believed)? _correction;
    private int _fusions;

    public LockpickSession(IStateReader reader, IInputSink input, SessionOptions? options = null, ILogger? logger = null)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _options = options ?? SessionOptions.Default;
        _log = logger ?? NullLogger.Instance;
    }

    /// <summary>Raised synchronously on the session's thread for every phase change / executed move.</summary>
    public event EventHandler<SessionEvent>? Progress;

    public SessionOptions Options => _options;

    /// <summary>Runs the session. Never throws for game/session problems; they are reported in the result.</summary>
    public async Task<SessionResult> RunAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("A LockpickSession can only be run once.");
        _ct = ct;
        var sw = Stopwatch.StartNew();
        SessionOutcome outcome;
        string message;
        try
        {
            await RunCoreAsync().ConfigureAwait(false);
            outcome = SessionOutcome.Failed;
            message = "Session ended without a result.";
        }
        catch (SessionEndException e)
        {
            outcome = e.Outcome;
            message = e.Message;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = SessionOutcome.Aborted;
            message = "Aborted by the user.";
        }
        catch (GameNotFocusedException e)
        {
            outcome = SessionOutcome.GameNotFocused;
            message = e.Message;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Lockpick session failed with an exception");
            outcome = SessionOutcome.Failed;
            message = $"Unexpected error: {e.Message}";
        }

        var result = new SessionResult(outcome, message, _links?.Clone(), _presses, sw.Elapsed)
        {
            Replans = _replans,
            InitialState = _initial,
            FinalState = _state,
            Navigation = _nav,
            EdgeBehavior = _edges,
            PicksBroken = _picksBroken,
            LockpicksRemaining = _picks,
        };
        SaveMemory(solved: outcome == SessionOutcome.Solved);
        var level = outcome is SessionOutcome.Solved or SessionOutcome.NotVisible or SessionOutcome.Aborted ? LogLevel.Information : LogLevel.Warning;
        _log.Log(level, "Session finished: {Result}. Final state {State}, replans {Replans}, edge behaviour {Edges}.{NewLine}{Links}",
            result, _state, _replans, _edges, Environment.NewLine, _links);
        _remaining = Array.Empty<Move>();
        Emit(SessionPhase.Done, result.ToString(), result);
        return result;
    }

    private async Task RunCoreAsync()
    {
        Emit(SessionPhase.Reading, "Reading the lock.");
        var det = await ReadAsync().ConfigureAwait(false);
        if (!det.MinigameVisible)
            throw End(SessionOutcome.NotVisible, "The lockpicking minigame is not visible." + (det.Diagnostics is { } d ? $" ({d})" : ""));
        var state = _state!;
        if (det.Solved || state.IsSolved) throw End(SessionOutcome.Solved, "The lock is already solved.");
        if (_picks == 0) throw End(SessionOutcome.OutOfLockpicks, "Out of lockpicks.");

        _initial = state;
        _plateCount = state.PlateCount;
        _mirror = _options.AssumeMirroredLinks;
        _edges = _options.KnownEdgeBehavior;
        _selectionObservable = det.SelectedPlate >= 0;
        if (_options.InitialLinks is { } prior && prior.PlateCount == _plateCount)
        {
            _links = prior.Clone();
            _priorInUse = true;
        }
        else
        {
            if (_options.InitialLinks is not null)
                _log.LogWarning("Ignoring initial links: they have {Prior} plates, the lock has {Count}.", _options.InitialLinks.PlateCount, _plateCount);
            _links = new LinkModel(_plateCount);
        }
        _startLayout = state;
        _log.LogInformation("Lock detected: {Count} plates, initial layout {State}, selected plate {Selected}.", _plateCount, state, _selected);
        Recall();

        await CalibrateNavigationAsync().ConfigureAwait(false);
        if (_options.MoveRightDelta is { } fixedRight)
        {
            _moveRightDelta = fixedRight < 0 ? -1 : 1;
            _log.LogInformation("Move keys from options: MoveRight changes the pin index by {Delta:+0;-0}.", _moveRightDelta);
        }

        var toProbe = ProbePlanner.PlatesNeedingProbe(_links);
        if (toProbe.Count > 0) await ProbePlatesAsync(toProbe).ConfigureAwait(false);
        // Normally the first probe that moves a plate settles the key direction (LearnMoveDirection). Only when nothing
        // moved at all (every press blocked - possibly because the guessed direction was wrong) test the other keys.
        if (_moveRightDelta is null && toProbe.Count > 0) await CalibrateMoveKeysAsync().ConfigureAwait(false);

        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            if (_recallDropped)
            {
                _recallDropped = false;
                await ProbePlatesAsync(ProbePlanner.PlatesNeedingProbe(_links)).ConfigureAwait(false);
            }
            var plan = await PlanAsync().ConfigureAwait(false);
            await ExecuteAsync(plan).ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------- navigation

    private async Task CalibrateNavigationAsync()
    {
        var n = _plateCount;
        if (_options.SelectUpDelta is { } fixedUp)
        {
            _nav = new NavigationModel(fixedUp < 0 ? -1 : 1, _options.SelectionWraps ?? false);
            _log.LogInformation("Navigation from options: {Nav}.", _nav);
            if (_selected < 0) await HomeSelectionAsync().ConfigureAwait(false);
            return;
        }
        if (n == 1)
        {
            _nav = new NavigationModel(1, false);
            _selected = 0;
            return;
        }

        Emit(SessionPhase.CalibratingNavigation, "Learning the plate selection keys.");
        if (_selected < 0)
        {
            _log.LogWarning("The detection does not report the selected plate; assuming SelectUp = +1 and no wrap.");
            _nav = new NavigationModel(1, _options.SelectionWraps ?? false);
            await HomeSelectionAsync().ConfigureAwait(false);
            return;
        }

        var unchanged = 0;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var s0 = _selected;
            var det = await PressAndReadAsync([GameKey.SelectUp], EffectKind.Select).ConfigureAwait(false);
            var s1 = det.SelectedPlate;
            if (s1 < 0 || s1 >= n)
            {
                _log.LogWarning("Selected plate not reported during calibration; assuming SelectUp = +1 and no wrap.");
                _selectionObservable = false;
                _nav = new NavigationModel(1, _options.SelectionWraps ?? false);
                _selected = Math.Clamp(s0 + 1, 0, n - 1);
                return;
            }

            NavigationModel? learned = null;
            if (s1 == s0)
            {
                // Could be the edge (no wrap) or a lost key press: conclude only after a second press without effect.
                if (++unchanged < 2) continue;
                if (s0 == 0) learned = new NavigationModel(-1, false);
                else if (s0 == n - 1) learned = new NavigationModel(1, false);
            }
            else if (n > 2 && s0 == n - 1 && s1 == 0) learned = new NavigationModel(1, true);
            else if (n > 2 && s0 == 0 && s1 == n - 1) learned = new NavigationModel(-1, true);
            else if (s1 == s0 + 1) learned = new NavigationModel(1, false);
            else if (s1 == s0 - 1) learned = new NavigationModel(-1, false);

            if (learned is not null)
            {
                if (_options.SelectionWraps is { } w) learned = learned with { Wraps = w };
                _nav = learned;
                _log.LogInformation("Navigation calibrated: SelectUp changes the plate index by {Delta:+0;-0}, wrap-around {Wrap} (observed {S0} -> {S1}).",
                    _nav.SelectUpDelta, _nav.Wraps, s0, s1);
                return;
            }
            unchanged = 0;
            _log.LogWarning("Unexpected selection change during calibration: {S0} -> {S1}; retrying.", s0, s1);
        }
        throw End(SessionOutcome.Failed, "The plate selection keys have no consistent visible effect (wrong key bindings?).");
    }

    /// <summary>
    /// Fallback when probing moved nothing: the presses so far all had no effect, which also happens when the guessed key
    /// direction (<see cref="SessionOptions.MoveRightDeltaGuess"/>) is wrong and every probe pushed its plate into its own
    /// edge. Presses, per plate, the key the probing did NOT use (inward under the opposite direction), plates not at an
    /// edge first; the first visible move settles the direction. In the real game the keys move the PLATE while the pin
    /// stays fixed on screen, so MoveRight LOWERS the pin index (MoveRightDelta = -1).
    /// </summary>
    private async Task CalibrateMoveKeysAsync()
    {
        Emit(SessionPhase.CalibratingNavigation, "Learning the plate move keys.");
        const int maxPos = LockConstants.HoleCount - 1;
        var from = Math.Max(0, _selected);
        var candidates = Enumerable.Range(0, _plateCount)
            .OrderBy(p => _state![p] is 0 or maxPos ? 1 : 0)
            .ThenBy(p => _nav.Distance(from, p, _plateCount))
            .ToList();
        foreach (var plate in candidates)
        {
            var state = _state!;
            // The direction the probing would choose (towards the center), pressed with the opposite key.
            var towardCenter = state[plate] <= LockConstants.Center ? Direction.Right : Direction.Left;
            var key = KeyFor(new Move(plate, towardCenter)) == GameKey.MoveRight ? GameKey.MoveLeft : GameKey.MoveRight;
            await NavigateToAsync(plate).ConfigureAwait(false);
            var before = _state!;
            var guess = new Move(plate, towardCenter); // only used if the minigame closes (lock opened)
            await PressAndReadAsync([key], EffectKind.Move, before: before, move: guess).ConfigureAwait(false);
            var after = _state!;
            var delta = after[plate] - before[plate];
            if (delta is 1 or -1)
            {
                var pressed = new Move(plate, (key == GameKey.MoveRight) == ((_options.MoveRightDeltaGuess < 0 ? -1 : 1) > 0) ? Direction.Right : Direction.Left);
                var actual = LearnMoveDirection(before, after, pressed);
                Observe(before, after, actual, ProbePlanner.Classify(before, after, actual, _initial, _lastPressBrokePick));
                Emit(SessionPhase.Probing, $"Probe {actual}: {before} -> {after}.");
                await ProbePlatesAsync(ProbePlanner.PlatesNeedingProbe(_links!)).ConfigureAwait(false);
                return;
            }
            if (after != before)
                _log.LogWarning("Move key calibration: unexpected change after {Key} on P{Plate}: {Before} -> {After}.", key, plate, before, after);
            else
                _log.LogDebug("Move key calibration: {Key} had no visible effect on P{Plate} at {State}.", key, plate, before);
        }
        _log.LogWarning("Could not observe the effect of the move keys; assuming MoveRight changes the pin index by {Guess:+0;-0}.", _options.MoveRightDeltaGuess);
    }

    /// <summary>Game key that performs <paramref name="move"/> (direction in pin-index space).</summary>
    private GameKey KeyFor(Move move) =>
        ((int)move.Direction == (_moveRightDelta ?? (_options.MoveRightDeltaGuess < 0 ? -1 : 1))) ? GameKey.MoveRight : GameKey.MoveLeft;

    /// <summary>
    /// While the move keys are not calibrated, the first press that visibly moves its plate settles the direction. When the
    /// assumption was wrong, the press is re-interpreted as the opposite move and everything learned from "no effect"
    /// presses (recorded with the wrong direction) is dropped.
    /// </summary>
    private Move LearnMoveDirection(LockState before, LockState after, Move move)
    {
        if (_moveRightDelta is not null) return move;
        var delta = after[move.Plate] - before[move.Plate];
        if (delta is not (1 or -1)) return move;
        var pressedRight = KeyFor(move) == GameKey.MoveRight;
        _moveRightDelta = pressedRight ? delta : -delta;
        _log.LogInformation("Move keys learned from {Move}: MoveRight changes the pin index by {Delta:+0;-0}.", move, _moveRightDelta);
        if (delta == (int)move.Direction) return move;

        var actual = new Move(move.Plate, delta > 0 ? Direction.Right : Direction.Left);
        _log.LogWarning("The move keys were assumed the wrong way round: {Move} was really {Actual}; forgetting blocked-move records.", move, actual);
        _blocked.Clear();
        _blockPatterns.Clear();
        _blocks.Clear();
        _ambiguous.Clear();
        // Edge evidence so far came only from "no effect" presses judged with the wrong direction (an own-edge push looked
        // like a linked plate blocking the move).
        if (_edges != _options.KnownEdgeBehavior)
            _log.LogInformation("Forgetting the edge behaviour {Edges} learned with the wrong key direction.", _edges);
        _edges = _options.KnownEdgeBehavior;
        _links = new LinkModel(_plateCount);
        RelearnHistory();
        return actual;
    }

    /// <summary>Moves the selection to plate 0 when the current selection is unknown (only possible without wrap).</summary>
    private async Task HomeSelectionAsync()
    {
        if (_nav.Wraps) throw End(SessionOutcome.Failed, "Cannot locate the selected plate: it is not detected and the selection wraps around.");
        var key = _nav.KeyForStep(-1);
        await PressAndReadAsync(Enumerable.Repeat(key, _plateCount - 1).ToArray(), EffectKind.Select).ConfigureAwait(false);
        _selected = 0;
        _log.LogInformation("Selected plate unknown: pressed {Key} {Count}x to select the bottom plate.", key, _plateCount - 1);
    }

    private async Task NavigateToAsync(int target)
    {
        for (var attempt = 0; attempt <= _options.MaxNavigationAttempts; attempt++)
        {
            if (_selected == target) return;
            var keys = _nav.KeysToSelect(_selected, target, _plateCount);
            if (!_options.VerifySelection || !_selectionObservable)
            {
                foreach (var key in keys) await PressAsync(key).ConfigureAwait(false);
                await SettleAsync(EffectKind.Select, Stopwatch.StartNew()).ConfigureAwait(false);
                _selected = target;
                return;
            }

            var det = await PressAndReadAsync(keys, EffectKind.Select, expectedSelection: target).ConfigureAwait(false);
            if (det.SelectedPlate < 0)
            {
                _selected = target;
                return;
            }
            if (det.SelectedPlate == target) return;
            _log.LogWarning("Selection mismatch: wanted plate {Target}, game shows {Actual} (attempt {Attempt}).", target, det.SelectedPlate, attempt + 1);
            if (attempt >= 1 && _options.SelectUpDelta is null && _plateCount > 1)
                await CalibrateNavigationAsync().ConfigureAwait(false);
        }
        throw End(SessionOutcome.Failed, $"Could not select plate {target}.");
    }

    // ---------------------------------------------------------------- probing

    private async Task ProbePlatesAsync(IEnumerable<int> plates)
    {
        var order = ProbePlanner.ProbeOrder(plates, _selected);
        Emit(SessionPhase.Probing, $"Probing plate links: {string.Join(", ", order.Select(p => "P" + p))}.");
        foreach (var plate in order) await ProbePlateAsync(plate).ConfigureAwait(false);
        _log.LogInformation("Probing finished at {State}.{NewLine}{Links}", _state, Environment.NewLine, _links);
    }

    private async Task ProbePlateAsync(int plate)
    {
        var links = _links!;
        for (var attempt = 0; attempt < _options.MaxProbeMovesPerPlate; attempt++)
        {
            var state = _state!;
            var code = state.Encode();
            var dir = ProbePlanner.ChooseProbeDirection(state, plate, links, _edges,
                d => _blocked.Contains((code, plate, d)) || _blockPatterns.Any(p => p.Plate == plate && p.Direction == d && p.Matches(state)));
            if (dir is null)
            {
                if (!links.IsPlateKnown(plate))
                    _log.LogDebug("No informative probe for plate {Plate} from {State}; the rest is left to exploration.", plate, state);
                return;
            }

            await NavigateToAsync(plate).ConfigureAwait(false);
            if (_state != state) continue; // something changed while selecting; re-evaluate

            var move = new Move(plate, dir.Value);
            await PressAndReadAsync([KeyFor(move)], EffectKind.Move, before: state, move: move).ConfigureAwait(false);
            if (_lastPressMisdirected || _lastPressLost) continue;
            var after = _state!;
            move = LearnMoveDirection(state, after, move);
            links = _links!;
            var kind = ProbePlanner.Classify(state, after, move, _initial, _lastPressBrokePick);
            Observe(state, after, move, kind);
            Emit(SessionPhase.Probing, $"Probe {move}: {state} -> {after} ({kind}).");
        }
    }

    /// <summary>Applies all observed moves to the current link model.</summary>
    private void RelearnHistory()
    {
        foreach (var (b, a, m) in AllMoves)
        {
            ProbePlanner.Learn(_links!, b, a, m, _edges);
            if (_mirror) _links!.TryMirrorColumn(m.Plate, m.Direction);
        }
    }

    /// <summary>
    /// Transfers what was learned about <paramref name="move"/> to the opposite direction of the same plate. When both
    /// directions were really observed and differ, the lock is not mirrored: the assumption is dropped and the model is
    /// rebuilt from the observations.
    /// </summary>
    private void Mirror(Move move, bool contradicted)
    {
        if (!_mirror) return;
        var opposite = ProbePlanner.Opposite(move.Direction);
        var oppositeSeen = AllMoves.Any(h => h.Move.Plate == move.Plate && h.Move.Direction == opposite);
        if (!(contradicted && oppositeSeen) && _links!.TryMirrorColumn(move.Plate, move.Direction)) return;
        if (!oppositeSeen)
        {
            // Nothing but guesses on the other side: replace them.
            _links!.ClearColumn(move.Plate, opposite);
            _links.TryMirrorColumn(move.Plate, move.Direction);
            return;
        }
        DropMirrorAssumption($"{move} is not the mirror image of the opposite press");
    }

    /// <summary>Rebuilds the link model from the real observations only, with both directions learned separately.</summary>
    private void DropMirrorAssumption(string reason)
    {
        _mirror = false;
        _log.LogWarning("{Reason}; learning both directions separately from now on.", reason);
        var fresh = new LinkModel(_plateCount);
        foreach (var (b, a, m) in AllMoves) ProbePlanner.Learn(fresh, b, a, m, _edges);
        ReplaceLinks(fresh);
    }

    /// <summary>Copies a model into <see cref="_links"/> in place, because callers hold a reference to it.</summary>
    private void ReplaceLinks(LinkModel fresh)
    {
        for (var mover = 0; mover < _plateCount; mover++)
        for (var t = 0; t < _plateCount; t++)
        {
            if (t == mover) continue;
            _links!.SetPossible(Direction.Left, mover, t, fresh.GetPossible(Direction.Left, mover, t));
            _links.SetPossible(Direction.Right, mover, t, fresh.GetPossible(Direction.Right, mover, t));
        }
    }

    // ---------------------------------------------------------------- memory

    /// <summary>Loads what earlier sessions learned about the lock on screen (the best record that was not rejected yet).</summary>
    private bool Recall()
    {
        if (_options.Memory is not { } memory || _priorInUse) return false;
        var start = _startLayout!;
        foreach (var record in memory.Find(start))
        {
            if (record.Initial.Length != _plateCount || _rejectedRecords.Contains(record.Id)) continue;
            var moves = record.Moves.Select(m => (new LockState(m.Before), new LockState(m.After), new Move(m.Plate, m.Direction))).ToList();
            if (!AgreesWithSession(moves)) continue;
            _recalledMoves.Clear();
            _recalledMoves.AddRange(moves);
            _recalledBlocks.Clear();
            _recalledBlocks.AddRange(record.Blocks.Select(b => (new LockState(b.Before), new Move(b.Plate, b.Direction))));
            _recordId = record.Id;
            _initial = new LockState(record.Initial);
            _mirror = _options.AssumeMirroredLinks && record.Mirrored;
            RebuildKnowledge();
            _log.LogInformation("Known lock (last seen {When:yyyy-MM-dd HH:mm}, {Outcome}): {Moves} moves and {Blocks} blocked moves remembered, {Unknown} link entries still unknown.",
                record.LastUsed.ToLocalTime(), record.Solved ? "opened" : "not opened yet", moves.Count, _recalledBlocks.Count, _links!.UnknownCount);
            return true;
        }
        return false;
    }

    /// <summary>Every move seen in this session has the same effect in the remembered ones (as far as they cover it).</summary>
    private bool AgreesWithSession(List<(LockState Before, LockState After, Move Move)> moves)
    {
        var model = new LinkModel(_plateCount);
        foreach (var (b, a, m) in moves) ProbePlanner.Learn(model, b, a, m, _edges);
        return _history.All(h => ProbePlanner.Learn(model, h.Before, h.After, h.Move, _edges).Contradictions == 0);
    }

    /// <summary>Link model and block rules from all remembered and own observations.</summary>
    private void RebuildKnowledge()
    {
        var fresh = new LinkModel(_plateCount);
        foreach (var (b, a, m) in AllMoves)
        {
            ProbePlanner.Learn(fresh, b, a, m, _edges);
            if (_mirror) fresh.TryMirrorColumn(m.Plate, m.Direction);
        }
        ReplaceLinks(fresh);
        _blocked.Clear();
        _blockPatterns.Clear();
        foreach (var (before, move) in _recalledBlocks.Concat(_blocks))
        {
            // Once the links of a move are known they say where it is blocked; a record that disagrees was a lost key press.
            if (_links!.IsColumnKnown(move.Plate, move.Direction)) continue;
            AddBlock(before, move);
        }
    }

    /// <summary>Adds the rules for a blocked move and learns from it. Returns the number of changed link entries.</summary>
    private int AddBlock(LockState before, Move move)
    {
        _blocked.Add((before.Encode(), move.Plate, move.Direction));
        var pattern = new BlockedPattern(move.Plate, move.Direction,
            ProbePlanner.BlockCandidates(_links!, before, move).Select(t => (t, before[t])).ToArray());
        if (pattern.Conditions.Count == 0) return 0;
        _blockPatterns.Add(pattern);
        _log.LogDebug("Block rule: {Pattern}.", pattern);
        var changed = ProbePlanner.MarkBlocked(_links!, before, move);
        if (changed > 0) Mirror(move, contradicted: false);
        return changed;
    }

    /// <summary>The effect of this move was not seen in this session yet, so the memory is in doubt when it turns out different.</summary>
    private bool KnownOnlyFromMemory(Move move) => _recalledMoves.Count > 0 && !_history.Any(h => h.Move == move);

    /// <summary>The lock behaves differently than remembered: use another matching record, or learn from scratch.</summary>
    private void RejectRecall(string reason)
    {
        _log.LogWarning("{Reason}: this is not the remembered lock; forgetting what was recalled.", reason);
        _rejectedRecords.Add(_recordId);
        _recordId = Guid.NewGuid().ToString("N");
        _recalledMoves.Clear();
        _recalledBlocks.Clear();
        _initial = _startLayout;
        _mirror = _options.AssumeMirroredLinks;
        _recallDropped = true;
        if (!Recall()) RebuildKnowledge();
    }

    /// <summary>Writes everything known about the lock to the memory. Called whenever something new was learned.</summary>
    private void SaveMemory(bool solved = false)
    {
        if (_options.Memory is not { } memory || _initial is null || _priorInUse || (_history.Count == 0 && _blocks.Count == 0)) return;
        const int perMove = 4, maxBlocks = 40; // the links are constant: a few samples of every move say everything
        try
        {
            var moves = AllMoves.Reverse().DistinctBy(h => (h.Move, h.Before.Encode()))
                .GroupBy(h => h.Move).SelectMany(g => g.Take(perMove)).Reverse()
                .Select(h => new RememberedMove(h.Move.Plate, h.Move.Direction, h.Before.ToArray(), h.After.ToArray())).ToArray();
            var blocks = _recalledBlocks.Concat(_blocks).Reverse().DistinctBy(b => (b.Move, b.Before.Encode())).Take(maxBlocks).Reverse()
                .Select(b => new RememberedBlock(b.Move.Plate, b.Move.Direction, b.Before.ToArray())).ToArray();
            memory.Save(new LockRecord
            {
                Id = _recordId,
                Initial = _initial.ToArray(),
                Last = solved || _state is null || _state == _initial ? null : _state.ToArray(),
                Moves = moves,
                Blocks = blocks,
                Mirrored = _mirror || !_options.AssumeMirroredLinks,
                Solved = solved,
                LastUsed = DateTimeOffset.UtcNow,
            });
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Remembering the lock failed.");
        }
    }

    /// <summary>Updates the link model and the edge behaviour from one observed move press.</summary>
    private LearnResult Observe(LockState before, LockState after, Move move, ObservationKind kind)
    {
        var links = _links!;
        var onlyMemory = KnownOnlyFromMemory(move);
        var uncertainty = links.Uncertainty;
        switch (kind)
        {
            case ObservationKind.Moved:
            {
                if (ProbePlanner.ShowsClamping(links, before, after, move)) SetEdgeBehavior(EdgeBehavior.Clamps, $"{move} at {before}");
                var lr = ProbePlanner.Learn(links, before, after, move, _edges);
                _history.Add((before, after, move));
                if (lr.Contradictions > 0 && onlyMemory)
                {
                    RejectRecall($"{move} moved {before} to {after}");
                    SaveMemory();
                    return lr;
                }
                if (lr.Contradictions > 0)
                    _log.LogWarning("{Move}: {Count} link entries contradicted earlier knowledge and were overwritten.", move, lr.Contradictions);
                Mirror(move, lr.Contradictions > 0);
                _log.LogDebug("Observed {Move}: {Before} -> {After}.", move, before, after);
                if (lr.Contradictions > 0 || links.Uncertainty != uncertainty) SaveMemory();
                return lr;
            }
            case ObservationKind.ResetOrMoved:
            {
                var key = (before.Encode(), move.Plate, move.Direction);
                if ((links.IsColumnKnown(move.Plate, move.Direction) && links.Apply(before, move) == after) || !_ambiguous.Add(key))
                {
                    // Consistent with the model, or the same result twice (a real block would have shown "no effect" once the
                    // strain counter restarted): accept as a real move.
                    return Observe(before, after, move, ObservationKind.Moved);
                }
                _log.LogWarning("{Move} at {Before} led to the initial layout: a real move or a pick break - not learned yet.", move, before);
                return default;
            }
            case ObservationKind.Blocked:
            case ObservationKind.Reset:
            {
                // Reset = blocked move whose strain broke the pick (the lock went back to the initial layout).
                if (kind == ObservationKind.Reset)
                    _log.LogWarning("{Move}: the lock returned to its initial layout {State} (pick broke?).", move, after);
                if (onlyMemory && links.IsCertainlySafe(before, move)) RejectRecall($"{move} is blocked at {before}");
                _blocked.Add((before.Encode(), move.Plate, move.Direction));
                var ownTarget = before[move.Plate] + (int)move.Direction;
                if (ownTarget < 0 || ownTarget >= LockConstants.HoleCount)
                {
                    _log.LogWarning("{Move} at {State}: the pushed plate is at its own edge - the pick was strained.", move, before);
                    return default;
                }
                var edgeTargets = Enumerable.Range(0, before.PlateCount)
                    .Any(t => t != move.Plate && (before[t] == 0 || before[t] == LockConstants.HoleCount - 1));
                if (!edgeTargets)
                {
                    _log.LogWarning("{Move} at {State}: no effect although no plate is at an edge (key press lost?).", move, before);
                    return default;
                }
                SetEdgeBehavior(EdgeBehavior.Blocks, $"{move} at {before}");
                var changed = AddBlock(before, move);
                _blocks.Add((before, move));
                SaveMemory();
                _log.LogWarning("{Move} at {State}: no effect (blocked by a linked plate at an edge; the pick may be strained). {Changed} entries updated.",
                    move, before, changed);
                return default;
            }
            default:
                _log.LogWarning("{Move}: inconsistent observation {Before} -> {After}; forgetting that column.", move, before, after);
                links.ClearColumn(move.Plate, move.Direction);
                return default;
        }
    }

    private void SetEdgeBehavior(EdgeBehavior behavior, string evidence)
    {
        if (_edges == behavior) return;
        if (_edges != EdgeBehavior.Unknown)
        {
            _log.LogWarning("Conflicting edge behaviour evidence: had {Old}, now {New} ({Evidence}); keeping {Old}.", _edges, behavior, evidence, _edges);
            return;
        }
        _edges = behavior;
        _log.LogInformation("Edge behaviour learned: a linked plate pushed past an edge {What} (evidence: {Evidence}).",
            behavior == EdgeBehavior.Blocks ? "blocks the whole move" : "is clamped", evidence);
        if (behavior == EdgeBehavior.Blocks)
        {
            // Earlier ambiguous edge observations are now exact: an outward link would have blocked those moves.
            RelearnHistory();
        }
    }

    // ---------------------------------------------------------------- planning & execution

    /// <summary>
    /// Planning cascade: safe optimal solution -> safe exploration of uncertain links -> ResetLock to the initial layout
    /// (if a safe way exists from there) -> aggressive exploration / solution (uncertain links assumed 0, known-blocked
    /// situations excluded) -> ResetLock as last resort -> unsolvable. <see cref="Plan.Nothing"/> = state changed, plan again.
    /// </summary>
    private async Task<Plan> PlanAsync()
    {
        Emit(SessionPhase.Solving, $"Searching for the shortest solution from {_state}.");
        var state = _state!;
        var selected = _selected;
        var links = _links!.Clone();
        var safe = new SolverOptions
        {
            SelectionWraps = _nav.Wraps,
            UncertainMovePenalty = _options.UncertainMovePenalty,
            Conservative = true,
            ForbiddenMoves = _blocked.ToHashSet(),
            BlockedPatterns = _blockPatterns.ToArray(),
            EdgesBlock = _edges == EdgeBehavior.Blocks,
        };
        var sw = Stopwatch.StartNew();
        var res = await SolveAsync(() => _solver.SolveDetailed(state, selected, links, safe, _ct)).ConfigureAwait(false);
        if (res is not null)
        {
            _log.LogInformation("Plan from {State} (selected P{Selected}): {Count} moves, {Presses} key presses, {Uncertain} uncertain, {Nodes} nodes, {Ms} ms: {Moves}",
                state, selected, res.Moves.Count, res.KeyPresses, res.UncertainMoves, res.NodesExpanded, sw.ElapsedMilliseconds, string.Join(' ', res.Moves));
            return new Plan(res.Moves, PlanKind.Safe);
        }

        if (_recalledMoves.Count > 0 && links.IsFullyKnown)
        {
            // A remembered lock can be solved, so this must be another one.
            RejectRecall($"No solution from {state}");
            return Plan.Nothing;
        }

        if (_mirror && links.IsFullyKnown)
        {
            // Half of the model is inferred, not observed: check the other directions before giving up on the lock.
            DropMirrorAssumption($"No solution from {state} if Left and Right mirror each other");
            await ProbePlatesAsync(ProbePlanner.PlatesNeedingProbe(_links!)).ConfigureAwait(false);
            return Plan.Nothing;
        }

        if (!links.IsFullyKnown)
        {
            res = await SolveAsync(() => _solver.Explore(state, selected, links, safe, _ct)).ConfigureAwait(false);
            if (res is not null) return ExplorePlan(res, PlanKind.Explore, "safely");
        }

        var initial = _initial!;
        if (CanResetLock && state != initial)
        {
            var fromInitial = await SolveAsync(() =>
                _solver.SolveDetailed(initial, -1, links, safe, _ct) ?? (links.IsFullyKnown ? null : _solver.Explore(initial, -1, links, safe, _ct))).ConfigureAwait(false);
            if (fromInitial is not null)
            {
                await ResetLockAsync($"no safe way forward from {state}, but there is one from the initial layout").ConfigureAwait(false);
                return Plan.Nothing;
            }
        }

        if (!links.IsFullyKnown)
        {
            var aggressive = safe with { Conservative = false };
            res = await SolveAsync(() => _solver.Explore(state, selected, links, aggressive, _ct)).ConfigureAwait(false);
            if (res is not null && res.Moves.Count > 0 && !IsSolvedBy(state, res.Moves, links)) return ExplorePlan(res, PlanKind.Aggressive, "aggressively");
            res = await SolveAsync(() => _solver.SolveDetailed(state, selected, links, aggressive, _ct)).ConfigureAwait(false);
            if (res is not null)
            {
                _log.LogWarning("No safe plan; executing an aggressive plan (uncertain links assumed 0): {Moves}", string.Join(' ', res.Moves));
                return new Plan(res.Moves, PlanKind.Aggressive);
            }
        }

        if (CanResetLock && state != initial)
        {
            await ResetLockAsync($"no way forward from {state}").ConfigureAwait(false);
            return Plan.Nothing;
        }

        if (_priorInUse)
        {
            // The prior links may be wrong: forget them, keep only what was observed in this session, and probe again.
            _priorInUse = false;
            _log.LogWarning("No solution with the prior links; discarding them and learning from scratch.");
            _links = new LinkModel(_plateCount);
            RelearnHistory();
            await ProbePlatesAsync(ProbePlanner.PlatesNeedingProbe(_links)).ConfigureAwait(false);
            return Plan.Nothing;
        }

        if (_recalledMoves.Count > 0)
        {
            RejectRecall($"No way forward from {state}");
            return Plan.Nothing;
        }

        if (_mirror)
        {
            // The inferred half of the model may be what hides the way forward.
            DropMirrorAssumption($"No way forward from {state} if Left and Right mirror each other");
            await ProbePlatesAsync(ProbePlanner.PlatesNeedingProbe(_links!)).ConfigureAwait(false);
            return Plan.Nothing;
        }

        throw End(SessionOutcome.Unsolvable, links.IsFullyKnown
            ? $"No solution exists from {state} with the learned links."
            : $"No solution found from {state} (some links are still unknown).");
    }

    private Plan ExplorePlan(SolverResult res, PlanKind kind, string how)
    {
        _log.LogInformation("No safe solution yet; exploring uncertain links {How} with {Count} moves: {Moves}", how, res.Moves.Count, string.Join(' ', res.Moves));
        Emit(SessionPhase.Probing, $"Exploring uncertain links {how}: {string.Join(' ', res.Moves)}.");
        return new Plan(res.Moves, kind);
    }

    private static bool IsSolvedBy(LockState state, IReadOnlyList<Move> moves, LinkModel links)
    {
        LockState? s = state;
        foreach (var m in moves)
        {
            s = links.Apply(s, m);
            if (s is null) return false;
        }
        return s.IsSolved;
    }

    private bool CanResetLock => _options.UseResetLock && _resetWorks && _lockResets < _options.MaxLockResets;

    private Task<SolverResult?> SolveAsync(Func<SolverResult?> solve) => Task.Run(solve, _ct);

    private async Task ResetLockAsync(string reason)
    {
        _lockResets++;
        Emit(SessionPhase.Replanning, $"Resetting the lock: {reason}.");
        _log.LogInformation("Pressing ResetLock ({N}/{Max}): {Reason}.", _lockResets, _options.MaxLockResets, reason);
        await PressAndReadAsync([GameKey.ResetLock], EffectKind.Reset).ConfigureAwait(false);
        // Plates slide several holes back; a reading taken during the slide is not the final layout. Re-read a few times.
        for (var i = 0; i < 3 && _state != _initial; i++)
        {
            await Task.Delay(Math.Max(200, _options.ResetSettleMs / 3), _ct).ConfigureAwait(false);
            await ReadAsync().ConfigureAwait(false);
        }
        if (_state != _initial)
        {
            _resetWorks = false;
            _log.LogWarning("ResetLock did not restore the initial layout {Initial} (observed {State}); not using it again.", _initial, _state);
        }
    }

    private async Task ExecuteAsync(Plan plan)
    {
        var links = _links!;
        var moves = plan.Moves;
        if (moves.Count == 0) return;
        _remaining = moves;
        Emit(SessionPhase.Executing, $"Executing {moves.Count} moves ({plan.Kind}).");
        for (var k = 0; k < moves.Count; k++)
        {
            var move = moves[k];
            var expected = _state!;
            await NavigateToAsync(move.Plate).ConfigureAwait(false);
            if (_state != expected)
            {
                CountReplan($"positions changed while selecting plate {move.Plate}: expected {expected}, observed {_state}");
                return;
            }

            var before = _state!;
            var predicted = links.Apply(before, move);
            if (predicted is null)
            {
                _log.LogWarning("Planned move {Move} is no longer valid at {State}; re-planning.", move, before);
                return;
            }
            var risky = !links.IsCertainlySafe(before, move);
            // Predicted only from the opposite press: when that fails, the assumption is wrong, not the observations.
            var inferred = _mirror && !AllMoves.Any(h => h.Move == move);
            var uncertaintyBefore = links.Uncertainty;
            if (_correction is { } c && predicted[c.Plate] != before[c.Plate])
                _correction = null; // the corrected plate moves: the misreading may not persist, judge the screen afresh
            var wasCalibrated = _moveRightDelta is not null;
            await PressAndReadAsync([KeyFor(move)], EffectKind.Move, before: before, move: move).ConfigureAwait(false);
            var after = _state!;
            _remaining = moves.Skip(k + 1).ToArray();
            if (_lastPressLost) return; // same state: plan again and repeat the press
            if (_lastPressMisdirected)
            {
                CountReplan($"{move} was pressed while another plate was selected");
                return;
            }
            if (!wasCalibrated)
            {
                var actual = LearnMoveDirection(before, after, move);
                if (actual != move)
                {
                    // The plan was built for the wrong key mapping: learn from what really happened and plan again.
                    Observe(before, after, actual, ProbePlanner.Classify(before, after, actual, _initial, _lastPressBrokePick));
                    return;
                }
            }

            if (after == predicted)
            {
                if (!links.IsColumnKnown(move.Plate, move.Direction)) Observe(before, after, move, ObservationKind.Moved);
                else _history.Add((before, after, move)); // more support for the known links
                Emit(SessionPhase.Executing, $"{move}: {before} -> {after}.");
                continue;
            }

            if (await TryFuseAsync(before, after, predicted, move).ConfigureAwait(false))
            {
                Emit(SessionPhase.Executing, $"{move}: {before} -> {_state} (screen corrected).");
                continue;
            }
            after = _state!;
            if (KnownOnlyFromMemory(move) && after != before)
            {
                // Look twice before giving up on the memory because of one reading.
                await Task.Delay(Math.Max(1, _options.PostEffectSettleMs), _ct).ConfigureAwait(false);
                await ReadAsync().ConfigureAwait(false);
                after = _state!;
                if (after == predicted)
                {
                    Observe(before, after, move, ObservationKind.Moved);
                    Emit(SessionPhase.Executing, $"{move}: {before} -> {after}.");
                    continue;
                }
            }

            var kind = ProbePlanner.Classify(before, after, move, _initial, _lastPressBrokePick);
            _log.LogWarning("Mismatch after {Move}: predicted {Predicted}, observed {After} ({Kind}).", move, predicted, after, kind);
            Emit(SessionPhase.Replanning, $"{move}: expected {predicted}, got {after} ({kind}).");
            var lr = Observe(before, after, move, kind);
            if (_recallDropped) return;
            if (inferred && !risky && kind is (ObservationKind.Moved or ObservationKind.Blocked or ObservationKind.Reset)
                && (kind != ObservationKind.Moved || lr.Contradictions > 0))
            {
                if (_mirror) DropMirrorAssumption($"{move} did not mirror the opposite press");
                return;
            }
            switch (kind)
            {
                case ObservationKind.Moved:
                    if (lr.Contradictions == 0 && links.Uncertainty < uncertaintyBefore)
                        _log.LogInformation("Learned uncertain links of {Move}; re-planning.", move);
                    else
                        CountReplan($"link model of {move} was wrong ({lr.Contradictions} contradictions)");
                    break;
                case ObservationKind.ResetOrMoved:
                    if (!risky && lr.Contradictions > 0) CountReplan($"{move} at {before} led to the initial layout");
                    break;
                case ObservationKind.Blocked:
                case ObservationKind.Reset:
                    if (risky)
                        _log.LogInformation("Risky move {Move} was blocked at {State}; it will be avoided there. Re-planning.", move, before);
                    else
                        CountReplan(kind == ObservationKind.Blocked
                            ? $"move {move} was blocked at {before}"
                            : $"the lock reset to its initial layout {after} (pick broke?)");
                    break;
                default:
                    CountReplan($"inconsistent observation after {move}: {before} -> {after}");
                    await ProbePlatesAsync([move.Plate]).ConfigureAwait(false);
                    break;
            }
            return;
        }
    }

    /// <summary>
    /// The screen contradicts a prediction. When the contradiction is a single plate off by one and the link that predicted
    /// its value was observed at least <see cref="SessionOptions.MinSupportToTrustModel"/> times (game links are
    /// deterministic), a misreading is more likely than a changed link - e.g. a rear plate whose outermost hole is hidden
    /// behind a shifted front plate. Re-reads once; if the screen still disagrees, trusts the model for that plate until
    /// it moves again. Returns true when <see cref="_state"/> now equals <paramref name="predicted"/>.
    /// </summary>
    private async Task<bool> TryFuseAsync(LockState before, LockState after, LockState predicted, Move move)
    {
        if (_options.MinSupportToTrustModel <= 0 || predicted.IsSolved) return false;
        // The moved plate itself must have moved as predicted (otherwise the move was blocked - a game event, not a misreading).
        if (after[move.Plate] != predicted[move.Plate] || !_links!.IsColumnKnown(move.Plate, move.Direction)) return false;
        var diff = Enumerable.Range(0, _plateCount).Where(t => after[t] != predicted[t]).ToList();
        if (diff.Count != 1) return false;
        var t = diff[0];
        if (Math.Abs(after[t] - predicted[t]) != 1) return false;
        var effect = predicted[t] - before[t];
        var support = Support(move, t, effect);
        if (support < _options.MinSupportToTrustModel) return false;

        // Maybe only late: look again after the animation surely finished.
        await Task.Delay(Math.Max(300, _options.PostEffectSettleMs), _ct).ConfigureAwait(false);
        await ReadAsync().ConfigureAwait(false);
        if (_state == predicted)
        {
            _log.LogInformation("{Move}: the second reading matches the prediction {Predicted}.", move, predicted);
            _history.Add((before, predicted, move));
            return true;
        }
        if (_state != after || _fusions >= _options.MaxReadingCorrections) return false;

        _fusions++;
        _correction = (t, after[t], predicted[t]);
        _state = predicted;
        _log.LogWarning("Suspect reading after {Move}: screen shows P{Plate}={Seen}, but that link was confirmed {Support}; " +
                        "trusting the model ({Predicted}) until the plate moves again (correction {N}/{Max}).",
            move, t, after[t], $"{support} times", predicted, _fusions, _options.MaxReadingCorrections);
        Emit(SessionPhase.Replanning, $"Suspect reading after {move}: P{t} shows {after[t]}, model says {predicted[t]}.");
        return true;
    }

    /// <summary>How often a move changed target <paramref name="target"/> by <paramref name="effect"/> (inside the range).</summary>
    private int Support(Move move, int target, int effect)
    {
        const int maxPos = LockConstants.HoleCount - 1;
        return _history.Count(h => h.Move == move && h.After[target] - h.Before[target] == effect
                                   && h.Before[target] + effect is >= 0 and <= maxPos);
    }

    private void CountReplan(string reason)
    {
        _replans++;
        _log.LogWarning("Re-plan {N}/{Max}: {Reason}.", _replans, _options.MaxReplans, reason);
        if (_replans > _options.MaxReplans)
            throw End(SessionOutcome.Failed, $"Giving up after {_options.MaxReplans} re-plans. Last problem: {reason}.");
    }

    // ---------------------------------------------------------------- I/O helpers

    private async Task PressAsync(GameKey key)
    {
        _ct.ThrowIfCancellationRequested();
        if (_presses >= _options.MaxKeyPresses)
            throw End(SessionOutcome.Failed, $"Key press limit ({_options.MaxKeyPresses}) reached.");
        _presses++;
        await _input.PressAsync(key, _ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Presses the keys, waits until their effect is visible (or the effect timeout passes - "no effect"), lets the
    /// animation settle and returns a validated stable reading. Ends the session when the lock is solved / the minigame vanished.
    /// </summary>
    private async Task<DetectionResult> PressAndReadAsync(IReadOnlyList<GameKey> keys, EffectKind kind,
        int expectedSelection = -1, LockState? before = null, Move? move = null)
    {
        var pre = _lastDetection;
        var picksBefore = _picks;
        var brokenBefore = _picksBroken;
        _lastPressMisdirected = false;
        _lastPressLost = false;
        _lastPressBrokePick = null;
        if (_correction is { } c && (kind == EffectKind.Reset || (kind == EffectKind.Move && (move is null || before is null
                || move.Value.Plate == c.Plate || !(_links?.GetEffect(move.Value.Direction, move.Value.Plate, c.Plate) is 0)))))
            _correction = null; // only a move that certainly leaves the corrected plate alone keeps the correction
        foreach (var key in keys) await PressAsync(key).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        long? effectAt = null;
        if (keys.Count > 0) effectAt = await WaitForEffectAsync(pre, kind, expectedSelection, sw).ConfigureAwait(false);
        await SettleAsync(kind, sw, effectAt).ConfigureAwait(false);
        var det = await ReadAfterPressAsync(before, move).ConfigureAwait(false);
        var counterDropped = _picksBroken > brokenBefore;
        var highlightLostMs = 0L;
        if (_selectionObservable && det.SelectedPlate < 0)
            (det, highlightLostMs) = await WaitForSelectionAsync(det, before, move).ConfigureAwait(false);
        counterDropped |= _picksBroken > brokenBefore;
        if (move is { } m && before is not null)
        {
            JudgePress(pre, det, before, m, picksBefore, counterDropped, highlightLostMs);
            if (_lastPressBrokePick == true && _options.AfterBreakSettleMs > 0)
                await Task.Delay(_options.AfterBreakSettleMs, _ct).ConfigureAwait(false);
            _lastPressLost = _firstMoveAfterBreak && _options.BreakMovesSelectionToFront && !_lastPressMisdirected
                             && _lastPressBrokePick != true && _state! == before;
            _firstMoveAfterBreak = _lastPressBrokePick == true;
            if (_lastPressLost)
                _log.LogInformation("{Move}: no effect right after a pick break - the game probably ignored the key; trying again.", m);
        }
        return det;
    }

    /// <summary>
    /// The highlight is gone: the game is busy (a pick broke, ~3.4 s) and ignores keys or applies them to the front plate.
    /// Waits until a plate is selected again and reads the settled state.
    /// </summary>
    private async Task<(DetectionResult Detection, long LostMs)> WaitForSelectionAsync(DetectionResult det, LockState? before, Move? move)
    {
        // Give up on waiting when the highlight repeatedly does not come back: then it is just not readable here.
        if (_options.SelectionReturnTimeoutMs <= 0 || _selectionWaitTimeouts >= 2) return (det, 0);
        _log.LogDebug("No plate is highlighted; waiting for the selection to come back.");
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < _options.SelectionReturnTimeoutMs)
        {
            await Task.Delay(Math.Max(1, _options.EffectPollIntervalMs), _ct).ConfigureAwait(false);
            var now = await _reader.ReadOnceAsync(_ct).ConfigureAwait(false);
            if (now is { MinigameVisible: true, SelectedPlate: < 0 }) continue;
            var lost = sw.ElapsedMilliseconds;
            det = await ReadAfterPressAsync(before, move).ConfigureAwait(false); // also handles a closed minigame
            if (det.SelectedPlate < 0) continue;
            _selectionWaitTimeouts = 0;
            _log.LogDebug("P{Plate} is selected again after {Ms} ms; the lock is at {State}.", det.SelectedPlate, lost, _state);
            return (det, lost);
        }
        _selectionWaitTimeouts++;
        _log.LogWarning("The selection highlight did not come back within {Ms} ms.", _options.SelectionReturnTimeoutMs);
        return (await ReadAfterPressAsync(before, move).ConfigureAwait(false), sw.ElapsedMilliseconds);
    }

    /// <summary>Decides whether the move press hit the intended plate and whether it broke the pick.</summary>
    private void JudgePress(DetectionResult? pre, DetectionResult det, LockState before, Move move, int? picksBefore, bool counterDropped, long highlightLostMs)
    {
        var after = _state!;
        if (_selectionObservable && pre is { SelectedPlate: var was } && was != move.Plate && det.SelectedPlate >= 0 && det.SelectedPlate != move.Plate)
        {
            // Never confirmed on screen before the press, and now the game shows another plate.
            _lastPressMisdirected = true;
            _log.LogWarning("{Move}: the game had P{Actual} selected, not P{Plate}; ignoring the result {After}.", move, det.SelectedPlate, move.Plate, after);
            return;
        }

        if (counterDropped)
        {
            _lastPressBrokePick = true;
            return;
        }

        if (_options.BreakMovesSelectionToFront && det.SelectedPlate >= 0)
        {
            const int breakHighlightMs = 600; // shorter gaps are single unclear frames
            var jumped = det.SelectedPlate != move.Plate && det.SelectedPlate == 0;
            if ((jumped || highlightLostMs >= breakHighlightMs) && (after == before || after == _initial))
            {
                _lastPressBrokePick = true;
                _log.LogWarning("{Move}: a lockpick broke (the selection went back to plate 0); the lock is at {State}.", move, after);
                return;
            }
            if (move.Plate != 0 && det.SelectedPlate == move.Plate && highlightLostMs < breakHighlightMs)
            {
                _lastPressBrokePick = false; // a break would have moved the selection
                return;
            }
        }

        // "Did not drop" needs a value from before the press.
        _lastPressBrokePick = _picks is null || picksBefore is null ? null : false;
    }

    /// <summary>
    /// Input and (cloud) streaming latency: a stable reading taken right after a press may still show the old state.
    /// Polls single frames until the expected kind of change is visible or <see cref="SessionOptions.EffectTimeoutMs"/> passes.
    /// </summary>
    /// <returns>Milliseconds after the press when the effect was first seen, or null (no effect / not waited).</returns>
    private async Task<long?> WaitForEffectAsync(DetectionResult? pre, EffectKind kind, int expectedSelection, Stopwatch sw)
    {
        if (_options.EffectTimeoutMs <= 0 || pre is not { MinigameVisible: true }) return null;
        if (kind == EffectKind.Select && pre.SelectedPlate < 0) return null; // selection is not observable
        while (true)
        {
            var det = await _reader.ReadOnceAsync(_ct).ConfigureAwait(false);
            if (HasEffect(pre, det, kind, expectedSelection)) return sw.ElapsedMilliseconds;
            if (sw.ElapsedMilliseconds >= _options.EffectTimeoutMs)
            {
                _log.LogDebug("No visible effect of the {Kind} press within {Ms} ms.", kind, _options.EffectTimeoutMs);
                return null;
            }
            await Task.Delay(Math.Max(1, _options.EffectPollIntervalMs), _ct).ConfigureAwait(false);
        }
    }

    private static bool HasEffect(DetectionResult pre, DetectionResult det, EffectKind kind, int expectedSelection)
    {
        if (!det.MinigameVisible || det.Solved != pre.Solved) return true;
        if (det.LockpicksRemaining is { } now && pre.LockpicksRemaining is { } was && now != was) return true; // pick broke
        if (kind == EffectKind.Select)
        {
            if (det.SelectedPlate < 0) return false;
            return expectedSelection >= 0 ? det.SelectedPlate == expectedSelection : det.SelectedPlate != pre.SelectedPlate;
        }
        return !det.Positions.SequenceEqual(pre.Positions);
    }

    /// <summary>
    /// Waits until the minimum settle time after the press has passed and - for moves and resets - until the slide
    /// animation that started with the first visible change (<paramref name="effectAt"/>) has finished.
    /// </summary>
    private async Task SettleAsync(EffectKind kind, Stopwatch sincePress, long? effectAt = null)
    {
        long settle = kind switch
        {
            EffectKind.Select => _options.SelectSettleMs,
            EffectKind.Reset => Math.Max(_options.MoveSettleMs, _options.ResetSettleMs),
            _ => _options.MoveSettleMs,
        };
        if (effectAt is { } seen && kind != EffectKind.Select)
            settle = Math.Max(settle, seen + (kind == EffectKind.Reset ? Math.Max(_options.PostEffectSettleMs, _options.ResetSettleMs) : _options.PostEffectSettleMs));
        var rest = settle - sincePress.ElapsedMilliseconds;
        if (rest > 0) await Task.Delay(TimeSpan.FromMilliseconds(rest), _ct).ConfigureAwait(false);
    }

    /// <summary>Stable read with validation; updates the current state and selection. Returns invisible results as they are.</summary>
    private async Task<DetectionResult> ReadAsync()
    {
        for (var attempt = 0; ; attempt++)
        {
            _ct.ThrowIfCancellationRequested();
            var det = await _reader.ReadStableAsync(_ct).ConfigureAwait(false);
            _lastDetection = det;
            TrackLockpicks(det);
            if (!det.MinigameVisible) return det;

            var state = LockState.FromDetection(det);
            string? problem = null;
            if (state is null) problem = $"invalid positions [{string.Join(' ', det.Positions)}]";
            else if (_plateCount > 0 && state.PlateCount != _plateCount) problem = $"plate count changed from {_plateCount} to {state.PlateCount}";
            else if (det.Confidence < _options.MinConfidence) problem = $"low confidence {det.Confidence:0.00}";

            if (problem is null)
            {
                state = ApplyCorrection(state!);
                _state = state;
                if (det.SelectedPlate >= 0 && det.SelectedPlate < state!.PlateCount)
                {
                    if (_selected >= 0 && _selected != det.SelectedPlate)
                        _log.LogDebug("Selected plate is {Actual} (tracked {Tracked}).", det.SelectedPlate, _selected);
                    _selected = det.SelectedPlate;
                }
                return det;
            }

            _log.LogWarning("Unusable detection ({Problem}); attempt {Attempt}. {Diag}", problem, attempt + 1, det.Diagnostics);
            if (attempt >= _options.MaxReadRetries)
                throw End(SessionOutcome.Failed, $"Unreliable detection: {problem}.");
        }
    }

    private LockState ApplyCorrection(LockState state)
    {
        if (_correction is not { } c) return state;
        if (state[c.Plate] == c.Believed)
        {
            _log.LogDebug("The screen agrees with the model again for P{Plate} ({Value}).", c.Plate, c.Believed);
            _correction = null;
            return state;
        }
        var corrected = state.With(c.Plate, c.Believed);
        if (state[c.Plate] != c.Seen || corrected.IsSolved)
        {
            // Something else happened (or the correction would claim an opened lock the game does not show): trust the screen.
            _log.LogWarning("Dropping the reading correction for P{Plate} (screen {Screen}, expected misreading {Seen}).", c.Plate, state[c.Plate], c.Seen);
            _correction = null;
            return state;
        }
        return corrected;
    }

    private void TrackLockpicks(DetectionResult det)
    {
        if (det.LockpicksRemaining is not { } now) return;
        if (_picks is { } was && now < was)
        {
            _picksBroken += was - now;
            _log.LogWarning("A lockpick broke ({Was} -> {Now} left).", was, now);
            // Observed in the real game: after a break the selection highlight disappears and, once it
            // returns, the FRONT plate (index 0) is selected. Assume that; the next verified navigation
            // corrects the tracked selection from the screen if the game behaves differently.
            if (_selected != 0 && _plateCount > 0)
            {
                _log.LogInformation("Assuming the selection returned to plate 0 after the pick broke (was {Selected}).", _selected);
                _selected = 0;
            }
        }
        _picks = now;
    }

    /// <summary>
    /// Reads after a key press; ends the session when solved or when the minigame disappeared
    /// (counted as solved when the press was a move that could have solved the lock).
    /// </summary>
    private async Task<DetectionResult> ReadAfterPressAsync(LockState? before, Move? move)
    {
        var det = await ReadAsync().ConfigureAwait(false);
        for (var i = 0; !det.MinigameVisible && i < _options.VanishRereads; i++)
            det = await ReadAsync().ConfigureAwait(false);
        if (!det.MinigameVisible)
        {
            if (det.Solved || (before is not null && move is { } m && ProbePlanner.CouldSolve(_links!, before, m)))
            {
                _state = LockState.Solved(_plateCount);
                throw End(SessionOutcome.Solved, "The minigame closed after a move that centers all pins - lock opened.");
            }
            if (det.LockpicksRemaining == 0 || _picks is <= 1)
                throw End(SessionOutcome.OutOfLockpicks, "Out of lockpicks: the minigame closed after the last pick broke.");
            throw End(SessionOutcome.Failed, "The minigame closed unexpectedly (interrupted by the game, e.g. the character was attacked, or closed by the player?) or could not be read."
                + (det.Diagnostics is { } why ? $" Last reading: {why}" : ""));
        }
        if (det.Solved || _state!.IsSolved) throw End(SessionOutcome.Solved, "All pins are centered - lock opened.");
        if (_picks == 0) throw End(SessionOutcome.OutOfLockpicks, $"Out of lockpicks ({_picksBroken} broke during this session).");
        return det;
    }

    private void Emit(SessionPhase phase, string message, SessionResult? result = null)
    {
        _log.LogDebug("[{Phase}] {Message}", phase, message);
        var handler = Progress;
        if (handler is null) return;
        try
        {
            handler(this, new SessionEvent(phase, message, _lastDetection, _links?.Clone(), _remaining, _presses) { Result = result });
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "A Progress handler threw.");
        }
    }

    private static SessionEndException End(SessionOutcome outcome, string message) => new(outcome, message);

    private sealed class SessionEndException(SessionOutcome outcome, string message) : Exception(message)
    {
        public SessionOutcome Outcome { get; } = outcome;
    }
}
