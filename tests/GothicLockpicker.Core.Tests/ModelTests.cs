using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;
using GothicLockpicker.Core.Probing;
using GothicLockpicker.Core.Solving;

namespace GothicLockpicker.Core.Tests;

public class LockStateTests
{
    [Fact]
    public void EncodeDecode_RoundTrips_ForRandomStates()
    {
        var rng = new Random(1);
        for (var i = 0; i < 2000; i++)
        {
            var n = rng.Next(1, 9);
            var p = Enumerable.Range(0, n).Select(_ => rng.Next(7)).ToArray();
            var s = new LockState(p);
            var code = s.Encode();
            Assert.InRange(code, 0, LockState.StateCount(n) - 1);
            Assert.Equal(s, LockState.Decode(code, n));
        }
    }

    [Fact]
    public void Encode_UsesPlateZeroAsLeastSignificantDigit()
    {
        Assert.Equal(1, new LockState(1, 0, 0).Encode());
        Assert.Equal(7, new LockState(0, 1, 0).Encode());
        Assert.Equal(6 * 49 + 3, new LockState(3, 0, 6).Encode());
        Assert.Equal(LockState.Solved(5).Encode(), LockState.SolvedCode(5));
        Assert.Equal(5_764_801, LockState.StateCount(8));
    }

    [Fact]
    public void IsSolved_OnlyWhenAllCentered()
    {
        Assert.True(LockState.Solved(4).IsSolved);
        Assert.False(new LockState(3, 3, 2, 3).IsSolved);
    }

    [Fact]
    public void Constructor_RejectsInvalidInput()
    {
        Assert.Throws<ArgumentException>(() => new LockState(3, 7));
        Assert.Throws<ArgumentException>(() => new LockState(-1));
        Assert.Throws<ArgumentException>(() => new LockState(Array.Empty<int>()));
        Assert.Throws<ArgumentException>(() => new LockState(new int[9]));
    }

    [Fact]
    public void Equality_AndToString()
    {
        Assert.Equal(new LockState(1, 2, 3), new LockState(1, 2, 3));
        Assert.True(new LockState(1, 2, 3) == new LockState(1, 2, 3));
        Assert.NotEqual(new LockState(1, 2, 3), new LockState(1, 2, 4));
        Assert.Equal("[1 2 3]", new LockState(1, 2, 3).ToString());
        Assert.Equal(new LockState(1, 5, 3), new LockState(1, 2, 3).With(1, 5));
    }

    [Fact]
    public void FromDetection_ValidatesAndHandlesInvisible()
    {
        Assert.Null(LockState.FromDetection(DetectionResult.NotVisible()));
        Assert.Null(LockState.FromDetection(new DetectionResult { MinigameVisible = true, Positions = [1, 9] }));
        Assert.Equal(new LockState(1, 2), LockState.FromDetection(new DetectionResult { MinigameVisible = true, Positions = [1, 2] }));
    }
}

public class LinkModelTests
{
    private static LinkModel Sample()
    {
        // 3 plates: P0 Left also moves P1 left and P2 right. P1 Left moves P2 left.
        var left = new int[3, 3];
        left[0, 1] = -1;
        left[0, 2] = 1;
        left[1, 2] = -1;
        return LinkModel.FromMatrices(left);
    }

    [Fact]
    public void Apply_UsesSeparateLeftAndRightColumns()
    {
        var left = new int[2, 2];
        var right = new int[2, 2];
        left[0, 1] = 1;   // P0 Left -> P1 +1
        right[0, 1] = 1;  // P0 Right -> P1 +1 (asymmetric, not the mirror)
        var m = LinkModel.FromMatrices(left, right);
        Assert.Equal(new LockState(2, 4), m.Apply(new LockState(3, 3), new Move(0, Direction.Left)));
        Assert.Equal(new LockState(4, 4), m.Apply(new LockState(3, 3), new Move(0, Direction.Right)));
    }

    [Fact]
    public void Apply_MirrorByDefault()
    {
        var m = Sample();
        Assert.Equal(new LockState(2, 2, 4), m.Apply(new LockState(3, 3, 3), new Move(0, Direction.Left)));
        Assert.Equal(new LockState(4, 4, 2), m.Apply(new LockState(3, 3, 3), new Move(0, Direction.Right)));
        Assert.Equal(new LockState(3, 2, 2), m.Apply(new LockState(3, 3, 3), new Move(1, Direction.Left)));
        Assert.Equal(new LockState(3, 3, 4), m.Apply(new LockState(3, 3, 3), new Move(2, Direction.Right)));
    }

    [Fact]
    public void Apply_ReturnsNullWhenAnyPlateLeavesRange()
    {
        var m = Sample();
        Assert.Null(m.Apply(new LockState(0, 3, 3), new Move(0, Direction.Left)));   // mover itself
        Assert.Null(m.Apply(new LockState(3, 0, 3), new Move(0, Direction.Left)));   // linked P1 -> -1
        Assert.Null(m.Apply(new LockState(3, 3, 6), new Move(0, Direction.Left)));   // linked P2 -> 7
        Assert.NotNull(m.Apply(new LockState(3, 6, 0), new Move(0, Direction.Left)));
    }

    [Fact]
    public void NewModel_IsUnknownExceptDiagonal()
    {
        var m = new LinkModel(4);
        Assert.False(m.IsFullyKnown);
        Assert.Equal(2 * 4 * 3, m.UnknownCount);
        Assert.Equal(-1, m.GetEffect(Direction.Left, 2, 2));
        Assert.Equal(1, m.GetEffect(Direction.Right, 2, 2));
        Assert.Null(m.GetEffect(Direction.Left, 2, 1));
        Assert.Equal(0, m.NominalEffect(Direction.Left, 2, 1));
        Assert.True(Sample().IsFullyKnown);
    }

    [Fact]
    public void SafetyChecks_RespectPossibleValues()
    {
        var m = new LinkModel(2);
        m.SetPossible(Direction.Right, 0, 1, LinkValues.Zero | LinkValues.Plus);
        Assert.True(m.IsCertainlySafe(new LockState(3, 5), new Move(0, Direction.Right)));
        Assert.False(m.IsCertainlySafe(new LockState(3, 6), new Move(0, Direction.Right)));
        Assert.False(m.IsCertainlyBlocked(new LockState(3, 6), new Move(0, Direction.Right)));
        m.SetEffect(Direction.Right, 0, 1, 1);
        Assert.True(m.IsCertainlyBlocked(new LockState(3, 6), new Move(0, Direction.Right)));
    }

    [Fact]
    public void Clone_IsIndependent_AndToStringShowsMatrix()
    {
        var m = Sample();
        var c = m.Clone();
        c.SetEffect(Direction.Left, 0, 1, null);
        Assert.True(m.IsFullyKnown);
        Assert.False(c.IsFullyKnown);
        var text = c.ToString();
        Assert.Contains("P0  L:", text);
        Assert.Contains("?", text);
        Assert.Contains("+1", text);
    }

    [Fact]
    public void Learn_SetsExactValuesAndKeepsEdgeAmbiguity()
    {
        var m = new LinkModel(4);
        var before = new LockState(3, 6, 2, 0);
        var after = new LockState(4, 6, 1, 0);
        var kind = ProbePlanner.Classify(before, after, new Move(0, Direction.Right), null);
        Assert.Equal(ObservationKind.Moved, kind);
        ProbePlanner.Learn(m, before, after, new Move(0, Direction.Right));
        Assert.Equal(LinkValues.Zero | LinkValues.Plus, m.GetPossible(Direction.Right, 0, 1));  // at right edge
        Assert.Equal(-1, m.GetEffect(Direction.Right, 0, 2));
        Assert.Equal(LinkValues.Zero | LinkValues.Minus, m.GetPossible(Direction.Right, 0, 3)); // at left edge
        Assert.False(m.IsColumnKnown(0, Direction.Right));
        // A later observation away from the edge resolves it.
        ProbePlanner.Learn(m, new LockState(3, 5, 3, 3), new LockState(4, 5, 2, 3), new Move(0, Direction.Right));
        Assert.True(m.IsColumnKnown(0, Direction.Right));
        Assert.Equal(0, m.GetEffect(Direction.Right, 0, 1));
    }

    [Fact]
    public void Classify_DetectsBlockedResetAndInconsistent()
    {
        var initial = new LockState(1, 5, 2);
        var move = new Move(0, Direction.Right);
        Assert.Equal(ObservationKind.Blocked, ProbePlanner.Classify(new LockState(2, 3, 3), new LockState(2, 3, 3), move, initial));
        Assert.Equal(ObservationKind.Reset, ProbePlanner.Classify(new LockState(2, 3, 3), initial, move, initial));
        Assert.Equal(ObservationKind.Inconsistent, ProbePlanner.Classify(new LockState(2, 3, 3), new LockState(2, 4, 3), move, initial));
    }

    [Fact]
    public void ProbeDirection_TowardCenterFirst_AndOnlyInformative()
    {
        var m = new LinkModel(3);
        Assert.Equal(Direction.Right, ProbePlanner.ChooseProbeDirection(new LockState(1, 3, 3), 0, m));
        Assert.Equal(Direction.Left, ProbePlanner.ChooseProbeDirection(new LockState(5, 3, 3), 0, m));
        Assert.Equal(Direction.Right, ProbePlanner.ChooseProbeDirection(new LockState(3, 3, 3), 0, m));
        Assert.Equal(Direction.Right, ProbePlanner.ChooseProbeDirection(new LockState(0, 3, 3), 0, m)); // Left would strain
        Assert.Equal(Direction.Left, ProbePlanner.ChooseProbeDirection(new LockState(1, 3, 3), 0, m, isBlockedHere: d => d == Direction.Right));

        // Known Right column -> Left is chosen even though Right points to the center.
        m.SetEffect(Direction.Right, 0, 1, 0);
        m.SetEffect(Direction.Right, 0, 2, 1);
        Assert.Equal(Direction.Left, ProbePlanner.ChooseProbeDirection(new LockState(1, 3, 3), 0, m));

        // Uncertain entry whose target sits at an edge and can only be {0, outward}: not informative unless edges block.
        m.SetEffect(Direction.Left, 0, 1, 0);
        m.SetPossible(Direction.Left, 0, 2, LinkValues.Zero | LinkValues.Plus);
        Assert.Null(ProbePlanner.ChooseProbeDirection(new LockState(3, 3, 6), 0, m));
        Assert.Equal(Direction.Left, ProbePlanner.ChooseProbeDirection(new LockState(3, 3, 6), 0, m, EdgeBehavior.Blocks));
        Assert.Equal(Direction.Left, ProbePlanner.ChooseProbeDirection(new LockState(3, 3, 5), 0, m));
    }

    [Fact]
    public void Learn_WithBlockingEdges_ResolvesEdgeTargets()
    {
        var m = new LinkModel(2);
        ProbePlanner.Learn(m, new LockState(3, 6), new LockState(4, 6), new Move(0, Direction.Right), EdgeBehavior.Blocks);
        Assert.Equal(0, m.GetEffect(Direction.Right, 0, 1));
    }

    [Fact]
    public void MarkBlocked_SingleEdgeCandidate_BecomesExact()
    {
        var m = new LinkModel(3);
        ProbePlanner.MarkBlocked(m, new LockState(3, 6, 3), new Move(0, Direction.Right));
        Assert.Equal(1, m.GetEffect(Direction.Right, 0, 1));
        var m2 = new LinkModel(3);
        m2.SetEffect(Direction.Right, 0, 1, 0);
        m2.SetEffect(Direction.Right, 0, 2, 0);
        ProbePlanner.MarkBlocked(m2, new LockState(3, 6, 0), new Move(0, Direction.Right));
        Assert.Equal(LinkValues.Zero | LinkValues.Plus, m2.GetPossible(Direction.Right, 0, 1));
        Assert.Equal(LinkValues.Zero | LinkValues.Minus, m2.GetPossible(Direction.Right, 0, 2));
    }

    [Fact]
    public void ShowsClamping_AndCouldSolve()
    {
        var m = new LinkModel(2);
        m.SetEffect(Direction.Right, 0, 1, 1);
        Assert.True(ProbePlanner.ShowsClamping(m, new LockState(3, 6), new LockState(4, 6), new Move(0, Direction.Right)));
        Assert.False(ProbePlanner.ShowsClamping(m, new LockState(3, 5), new LockState(4, 6), new Move(0, Direction.Right)));
        Assert.True(ProbePlanner.CouldSolve(m, new LockState(2, 2), new Move(0, Direction.Right)));
        Assert.False(ProbePlanner.CouldSolve(m, new LockState(2, 3), new Move(0, Direction.Right)));
        Assert.True(ProbePlanner.CouldSolve(new LinkModel(2), new LockState(2, 3), new Move(0, Direction.Right)));
    }

    [Fact]
    public void Classify_UsesLockpickCounterEvidence()
    {
        var initial = new LockState(2, 3, 3);
        var before = new LockState(3, 3, 3).With(0, 1); // [1 3 3]
        var move = new Move(0, Direction.Right);
        // [1 3 3] -> [2 3 3] equals the initial layout: ambiguous without the counter.
        Assert.Equal(ObservationKind.ResetOrMoved, ProbePlanner.Classify(before, initial, move, initial, null));
        Assert.Equal(ObservationKind.Moved, ProbePlanner.Classify(before, initial, move, initial, false));
        Assert.Equal(ObservationKind.Reset, ProbePlanner.Classify(before, initial, move, initial, true));
        Assert.Equal(ObservationKind.Blocked, ProbePlanner.Classify(before, before, move, initial, true));
        Assert.Equal(ObservationKind.Inconsistent, ProbePlanner.Classify(before, new LockState(2, 4, 3), move, initial, true));
    }

    [Fact]
    public void ProbeOrder_SweepsNearSideFirst()
    {
        Assert.Equal([2, 1, 0, 3, 4], ProbePlanner.ProbeOrder([0, 1, 2, 3, 4], 2));
        Assert.Equal([6, 5, 4, 3, 2, 1, 0], ProbePlanner.ProbeOrder([0, 1, 2, 3, 4, 5, 6], 5));
        Assert.Equal([0, 1, 3], ProbePlanner.ProbeOrder([3, 1, 0], -1));
    }

    [Fact]
    public void Navigation_KeysAndDistance()
    {
        var nav = new NavigationModel(1, false);
        Assert.Equal([GameKey.SelectUp, GameKey.SelectUp], nav.KeysToSelect(1, 3, 5));
        Assert.Equal([GameKey.SelectDown], nav.KeysToSelect(1, 0, 5));
        var inv = new NavigationModel(-1, true);
        Assert.Equal([GameKey.SelectUp], inv.KeysToSelect(0, 4, 5));     // wrap: 0 -> 4 is one step of -1
        Assert.Equal(1, inv.Distance(0, 4, 5));
        Assert.Equal(4, nav.Distance(0, 4, 5));
    }

    [Fact]
    public void MovePlanner_ProducesConcreteKeys()
    {
        var plan = MovePlanner.Build([new Move(2, Direction.Left), new Move(0, Direction.Right)], 1, 4, new NavigationModel(-1, false));
        Assert.Equal([GameKey.SelectDown, GameKey.MoveLeft, GameKey.SelectUp, GameKey.SelectUp, GameKey.MoveRight], plan.Keys.ToArray());
        Assert.Equal(5, plan.KeyPresses);
    }
}
