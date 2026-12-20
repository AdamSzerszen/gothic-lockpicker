using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;

namespace GothicLockpicker.Core.Simulation;

/// <summary>What the simulated game does when a move would push a LINKED plate outside 0..6.
/// (Pushing the selected plate itself past its edge always strains the pick.)</summary>
public enum EdgePolicy
{
    /// <summary>Nothing moves, no strain.</summary>
    BlockWholeMove,
    /// <summary>Nothing moves and the pick is strained.</summary>
    StrainAndBlock,
    /// <summary>The move happens; linked plates that would leave the range stay at the edge. No strain.</summary>
    ClampLinked,
}

/// <summary>Configuration of a simulated lock.</summary>
public sealed record LockSimulatorConfig
{
    /// <summary>Initial pin positions (index 0 = bottom). Also the layout the lock resets to.</summary>
    public required int[] InitialPositions { get; init; }

    /// <summary>Effect of a Left press: [mover, target] in {-1,0,1}; diagonal ignored (the mover moves -1).</summary>
    public required int[,] LeftEffects { get; init; }

    /// <summary>Effect of a Right press: [mover, target]; null = mirror of <see cref="LeftEffects"/> (negated).</summary>
    public int[,]? RightEffects { get; init; }

    public EdgePolicy EdgePolicy { get; init; } = EdgePolicy.BlockWholeMove;

    /// <summary>Strains until the pick breaks.</summary>
    public int StrainsBeforeBreak { get; init; } = 2;

    /// <summary>
    /// A pick break resets the lock to its initial layout (guides: Untrained skill). Default false = plates stay where they are,
    /// as observed in the real game (the lockpick counter just drops).
    /// </summary>
    public bool ResetOnBreak { get; init; }

    /// <summary>
    /// Emulates the break animation of the real game: for this many ms no plate is highlighted and keys are ignored, then the
    /// front plate is selected (and, with <see cref="ResetOnBreak"/>, the lock is back in its initial layout). 0 = instant,
    /// selection unchanged.
    /// </summary>
    public int BreakAnimationMs { get; init; }

    /// <summary>Emulates the real game: the first key press after a break animation is ignored.</summary>
    public bool IgnoresFirstMoveAfterBreak { get; init; }

    /// <summary>Report the lockpick counter only after the first break (emulates a number the vision cannot read).</summary>
    public bool CounterReadableOnlyAfterBreak { get; init; }

    /// <summary>Lockpicks in the inventory, reported as <see cref="DetectionResult.LockpicksRemaining"/>; a break consumes one,
    /// at 0 the minigame closes. Null = unlimited and not reported.</summary>
    public int? InitialLockpicks { get; init; } = 99;

    /// <summary>After this many breaks the minigame closes (no picks left); null = unlimited picks.</summary>
    public int? MaxBreaks { get; init; }

    public bool SelectionWraps { get; init; }

    /// <summary>Index change caused by SelectUp: +1 or -1.</summary>
    public int SelectUpDelta { get; init; } = 1;

    /// <summary>
    /// Pin index change of the moved plate caused by MoveRight: +1 or -1. The real game is -1: the key moves the PLATE,
    /// so the pin (fixed on screen) ends up one hole further LEFT on it.
    /// </summary>
    public int MoveRightDelta { get; init; } = 1;

    public int InitialSelectedPlate { get; init; }

    /// <summary>The minigame closes as soon as the lock is solved.</summary>
    public bool CloseWhenSolved { get; init; }

    /// <summary>Report the selected plate in detections (false = SelectedPlate -1).</summary>
    public bool ReportSelection { get; init; } = true;

    /// <summary>
    /// Input-to-screen latency in ms (emulates cloud streaming): a key press reaches the game only after this delay, so
    /// readings taken right after a press still show the old state. 0 = immediate.
    /// </summary>
    public int LatencyMs { get; init; }

    public int PlateCount => InitialPositions.Length;

    /// <summary>Effect of a move of <paramref name="mover"/> on <paramref name="target"/>.</summary>
    public int Effect(Direction direction, int mover, int target)
    {
        if (mover == target) return (int)direction;
        return direction == Direction.Left
            ? LeftEffects[mover, target]
            : RightEffects is null ? -LeftEffects[mover, target] : RightEffects[mover, target];
    }

    /// <summary>The exact (fully known) link model of this lock.</summary>
    public LinkModel ToLinkModel()
    {
        var n = PlateCount;
        var right = new int[n, n];
        for (var m = 0; m < n; m++)
        for (var t = 0; t < n; t++)
            right[m, t] = m == t ? 1 : Effect(Direction.Right, m, t);
        return LinkModel.FromMatrices(LeftEffects, right);
    }

    public override string ToString() =>
        $"{PlateCount} plates {new LockState(InitialPositions)}, {EdgePolicy}, wrap={SelectionWraps}, up={SelectUpDelta:+0;-0}, right={MoveRightDelta:+0;-0}, " +
        $"{(RightEffects is null ? "mirrored" : "asymmetric")}";
}

/// <summary>
/// In-memory lockpicking minigame. Implements <see cref="IStateReader"/> and <see cref="IInputSink"/> so a
/// <see cref="Session.LockpickSession"/> can run against it. Thread-safe.
/// </summary>
public sealed class LockSimulator : IStateReader, IInputSink
{
    private readonly object _sync = new();
    private readonly int[] _positions;
    private readonly List<GameKey> _pressLog = new();
    private readonly Queue<(long Due, GameKey Key)> _pending = new();
    private int _selected;
    private bool _solved;
    private bool _visible = true;
    private int _strains;
    private int? _lockpicks;
    private long _breakUntil;
    private bool _ignoreNextMove;

    public LockSimulator(LockSimulatorConfig config)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        var n = config.PlateCount;
        if (n < LockConstants.MinPlates || n > LockConstants.MaxPlates) throw new ArgumentException("Invalid plate count.", nameof(config));
        if (config.LeftEffects.GetLength(0) != n || config.LeftEffects.GetLength(1) != n) throw new ArgumentException("LeftEffects size mismatch.", nameof(config));
        if (config.RightEffects is not null && (config.RightEffects.GetLength(0) != n || config.RightEffects.GetLength(1) != n))
            throw new ArgumentException("RightEffects size mismatch.", nameof(config));
        if (config.SelectUpDelta is not (1 or -1)) throw new ArgumentException("SelectUpDelta must be +1 or -1.", nameof(config));
        if (config.MoveRightDelta is not (1 or -1)) throw new ArgumentException("MoveRightDelta must be +1 or -1.", nameof(config));
        if (config.InitialSelectedPlate < 0 || config.InitialSelectedPlate >= n) throw new ArgumentException("Invalid initial selection.", nameof(config));
        _ = new LockState(config.InitialPositions); // validates positions
        _positions = (int[])config.InitialPositions.Clone();
        _selected = config.InitialSelectedPlate;
        _solved = _positions.All(p => p == LockConstants.Center);
        _lockpicks = config.InitialLockpicks;
    }

    /// <summary>Lockpicks left (null = unlimited / not reported).</summary>
    public int? LockpicksRemaining { get { lock (_sync) { ProcessDue(); return _lockpicks; } } }

    public LockSimulatorConfig Config { get; }

    /// <summary>False simulates a game window without focus: presses throw <see cref="GameNotFocusedException"/>.</summary>
    public bool Focused { get; set; } = true;

    /// <summary>Optional hook invoked before each press is processed (tests: cancel, unfocus, ...).</summary>
    public Action<GameKey, LockSimulator>? BeforePress { get; set; }

    /// <summary>Optional reading distortion (emulates detector misreadings): true positions in, reported positions out.</summary>
    public Func<int[], int[]>? DistortReading { get; set; }

    public bool Visible { get { lock (_sync) { ProcessDue(); return _visible; } } set { lock (_sync) _visible = value; } }
    public bool IsSolved { get { lock (_sync) { ProcessDue(); return _solved; } } }
    public int SelectedPlate { get { lock (_sync) { ProcessDue(); return _selected; } } }
    public LockState State { get { lock (_sync) { ProcessDue(); return new LockState(_positions); } } }

    /// <summary>Key presses sent but not yet received by the simulated game (latency).</summary>
    public int PendingPresses { get { lock (_sync) { ProcessDue(); return _pending.Count; } } }

    /// <summary>Applies all pending presses immediately (tests).</summary>
    public void Flush()
    {
        lock (_sync)
            while (_pending.Count > 0) Apply(_pending.Dequeue().Key);
    }

    public int KeyPresses { get; private set; }
    public int MovePresses { get; private set; }
    /// <summary>Total strains over the simulator's lifetime.</summary>
    public int Strains { get; private set; }
    public int Breaks { get; private set; }
    public int Reads { get; private set; }

    public IReadOnlyList<GameKey> PressLog { get { lock (_sync) return _pressLog.ToArray(); } }

    /// <summary>Current detection as the vision module would report it.</summary>
    public DetectionResult Snapshot()
    {
        lock (_sync)
        {
            ProcessDue();
            if (!_visible) return DetectionResult.NotVisible("simulator: hidden");
            return new DetectionResult
            {
                MinigameVisible = true,
                Positions = DistortReading is { } distort ? distort((int[])_positions.Clone()) : (int[])_positions.Clone(),
                SelectedPlate = Config.ReportSelection && _breakUntil == 0 ? _selected : -1,
                Solved = _solved,
                Confidence = 1.0,
                LockpicksRemaining = Config.CounterReadableOnlyAfterBreak && Breaks == 0 ? null : _lockpicks,
            };
        }
    }

    public Task<DetectionResult> ReadOnceAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync) Reads++;
        return Task.FromResult(Snapshot());
    }

    public Task<DetectionResult> ReadStableAsync(CancellationToken ct) => ReadOnceAsync(ct);

    public Task PressAsync(GameKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BeforePress?.Invoke(key, this);
        ct.ThrowIfCancellationRequested();
        if (!Focused) throw new GameNotFocusedException();
        lock (_sync) Press(key);
        return Task.CompletedTask;
    }

    /// <summary>Synchronous press (no focus check / hook); subject to <see cref="LockSimulatorConfig.LatencyMs"/>.</summary>
    public void Press(GameKey key)
    {
        lock (_sync)
        {
            KeyPresses++;
            _pressLog.Add(key);
            if (Config.LatencyMs <= 0)
            {
                ProcessDue();
                Apply(key);
                return;
            }
            _pending.Enqueue((Environment.TickCount64 + Config.LatencyMs, key));
        }
    }

    private void ProcessDue()
    {
        var now = Environment.TickCount64;
        while (_pending.Count > 0 && _pending.Peek().Due <= now) Apply(_pending.Dequeue().Key);
        if (_breakUntil == 0 || now < _breakUntil) return;
        _breakUntil = 0;
        _selected = 0;
        _ignoreNextMove = Config.IgnoresFirstMoveAfterBreak;
        if (Config.ResetOnBreak) Array.Copy(Config.InitialPositions, _positions, Config.PlateCount);
    }

    private void Apply(GameKey key)
    {
        if (!_visible || _solved || _breakUntil != 0) return;
        var n = Config.PlateCount;
        switch (key)
        {
            case GameKey.SelectUp:
            case GameKey.SelectDown:
            {
                var step = key == GameKey.SelectUp ? Config.SelectUpDelta : -Config.SelectUpDelta;
                var next = _selected + step;
                if (next < 0 || next >= n)
                {
                    if (!Config.SelectionWraps) return;
                    next = (next + n) % n;
                }
                _selected = next;
                return;
            }
            case GameKey.ResetLock:
                Array.Copy(Config.InitialPositions, _positions, n);
                return;
            case GameKey.MoveLeft:
            case GameKey.MoveRight:
                MovePresses++;
                if (_ignoreNextMove)
                {
                    _ignoreNextMove = false;
                    return;
                }
                // Direction in pin-index space (what the link model describes).
                DoMove((key == GameKey.MoveRight) == (Config.MoveRightDelta > 0) ? Direction.Right : Direction.Left);
                return;
        }
    }

    private void DoMove(Direction dir)
    {
        var n = Config.PlateCount;
        var i = _selected;
        var maxPos = LockConstants.HoleCount - 1;
        if (_positions[i] + (int)dir is < 0 or > LockConstants.HoleCount - 1)
        {
            Strain();
            return;
        }

        var next = new int[n];
        var outOfRange = false;
        for (var t = 0; t < n; t++)
        {
            next[t] = _positions[t] + Config.Effect(dir, i, t);
            if (next[t] < 0 || next[t] > maxPos) outOfRange = true;
        }
        if (outOfRange)
        {
            switch (Config.EdgePolicy)
            {
                case EdgePolicy.BlockWholeMove:
                    return;
                case EdgePolicy.StrainAndBlock:
                    Strain();
                    return;
                case EdgePolicy.ClampLinked:
                    for (var t = 0; t < n; t++) next[t] = Math.Clamp(next[t], 0, maxPos);
                    break;
            }
        }
        Array.Copy(next, _positions, n);
        if (_positions.All(p => p == LockConstants.Center))
        {
            _solved = true;
            if (Config.CloseWhenSolved) _visible = false;
        }
    }

    private void Strain()
    {
        Strains++;
        _strains++;
        if (_strains < Config.StrainsBeforeBreak) return;
        _strains = 0;
        Breaks++;
        if (Config.BreakAnimationMs > 0) _breakUntil = Environment.TickCount64 + Config.BreakAnimationMs;
        else if (Config.ResetOnBreak) Array.Copy(Config.InitialPositions, _positions, Config.PlateCount);
        if (_lockpicks is not null)
        {
            _lockpicks--;
            if (_lockpicks <= 0) _visible = false;
        }
        if (Config.MaxBreaks is { } max && Breaks >= max) _visible = false;
    }
}
