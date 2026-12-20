using System.Text;
using GothicLockpicker.Core.Abstractions;

namespace GothicLockpicker.Core.Model;

/// <summary>Set of values a link entry may still have. A single flag = known value; <see cref="Any"/> = nothing known.</summary>
[Flags]
public enum LinkValues : byte
{
    None = 0,
    Minus = 1,
    Zero = 2,
    Plus = 4,
    Any = Minus | Zero | Plus,
}

/// <summary>
/// Hidden plate links of one lock, learned by observation.
/// For every direction (Left/Right, stored separately - no mirror assumption) and every moved plate ("mover")
/// the model holds the effect on every plate ("target"): -1, 0 or +1, or a set of still-possible values when the
/// observation was ambiguous (e.g. the target sat at an edge and did not move) or was never made.
/// The diagonal (effect of a move on the moved plate itself) is always the move direction.
/// This class is mutable; use <see cref="Clone"/> for snapshots.
/// </summary>
public sealed class LinkModel
{
    private readonly LinkValues[] _cells; // [dirIndex * n * n + mover * n + target]

    /// <summary>Creates a model with all off-diagonal entries unknown.</summary>
    public LinkModel(int plateCount)
    {
        if (plateCount < LockConstants.MinPlates || plateCount > LockConstants.MaxPlates)
            throw new ArgumentOutOfRangeException(nameof(plateCount));
        PlateCount = plateCount;
        _cells = new LinkValues[2 * plateCount * plateCount];
        for (var d = 0; d < 2; d++)
        for (var m = 0; m < plateCount; m++)
        for (var t = 0; t < plateCount; t++)
            _cells[Index(d, m, t)] = m == t ? ToFlag(d == 0 ? -1 : 1) : LinkValues.Any;
    }

    private LinkModel(int plateCount, LinkValues[] cells)
    {
        PlateCount = plateCount;
        _cells = cells;
    }

    public int PlateCount { get; }

    /// <summary>
    /// Fully known model from effect matrices indexed [mover, target] with values in {-1,0,1}.
    /// The diagonal is ignored. <paramref name="right"/> null = mirror of <paramref name="left"/> (right = -left).
    /// </summary>
    public static LinkModel FromMatrices(int[,] left, int[,]? right = null)
    {
        ArgumentNullException.ThrowIfNull(left);
        var n = left.GetLength(0);
        if (left.GetLength(1) != n) throw new ArgumentException("Matrix must be square.", nameof(left));
        if (right is not null && (right.GetLength(0) != n || right.GetLength(1) != n))
            throw new ArgumentException("Right matrix size differs from left.", nameof(right));
        var model = new LinkModel(n);
        for (var m = 0; m < n; m++)
        for (var t = 0; t < n; t++)
        {
            if (m == t) continue;
            model.SetEffect(Direction.Left, m, t, left[m, t]);
            model.SetEffect(Direction.Right, m, t, right is null ? -left[m, t] : right[m, t]);
        }
        return model;
    }

    public LinkModel Clone() => new(PlateCount, (LinkValues[])_cells.Clone());

    public LinkValues GetPossible(Direction direction, int mover, int target) => _cells[Index(direction, mover, target)];

    /// <summary>Known effect, or null when more than one value is still possible.</summary>
    public int? GetEffect(Direction direction, int mover, int target) => FromFlag(GetPossible(direction, mover, target));

    public bool IsKnown(Direction direction, int mover, int target) => FromFlag(GetPossible(direction, mover, target)) is not null;

    /// <summary>Sets a known effect (-1, 0, +1) or, with null, marks the entry completely unknown.</summary>
    public void SetEffect(Direction direction, int mover, int target, int? value) =>
        SetPossible(direction, mover, target, value is null ? LinkValues.Any : ToFlag(value.Value));

    public void SetPossible(Direction direction, int mover, int target, LinkValues values)
    {
        if (mover == target) throw new ArgumentException("The effect of a move on the moved plate itself is fixed.");
        if (values == LinkValues.None || (values & ~LinkValues.Any) != 0)
            throw new ArgumentOutOfRangeException(nameof(values));
        _cells[Index(direction, mover, target)] = values;
    }

    /// <summary>
    /// Narrows the opposite direction of a plate to the negated values of <paramref name="direction"/>.
    /// Returns false (and changes nothing) when the two columns contradict a mirrored lock.
    /// </summary>
    public bool TryMirrorColumn(int mover, Direction direction)
    {
        var opposite = direction == Direction.Left ? Direction.Right : Direction.Left;
        var merged = new LinkValues[PlateCount];
        for (var t = 0; t < PlateCount; t++)
        {
            if (t == mover) continue;
            merged[t] = GetPossible(opposite, mover, t) & Negate(GetPossible(direction, mover, t));
            if (merged[t] == LinkValues.None) return false;
        }
        for (var t = 0; t < PlateCount; t++)
        {
            if (t == mover) continue;
            SetPossible(opposite, mover, t, merged[t]);
            SetPossible(direction, mover, t, Negate(merged[t]));
        }
        return true;
    }

    private static LinkValues Negate(LinkValues v) =>
        (v & LinkValues.Zero) | ((v & LinkValues.Minus) != 0 ? LinkValues.Plus : 0) | ((v & LinkValues.Plus) != 0 ? LinkValues.Minus : 0);

    /// <summary>Marks every off-diagonal entry of one column (mover + direction) unknown.</summary>
    public void ClearColumn(int mover, Direction direction)
    {
        for (var t = 0; t < PlateCount; t++)
            if (t != mover) _cells[Index(direction, mover, t)] = LinkValues.Any;
    }

    /// <summary>All effects of moving <paramref name="mover"/> in <paramref name="direction"/> are known.</summary>
    public bool IsColumnKnown(int mover, Direction direction)
    {
        for (var t = 0; t < PlateCount; t++)
            if (!IsKnown(direction, mover, t)) return false;
        return true;
    }

    /// <summary>Both columns (Left and Right) of the plate are known.</summary>
    public bool IsPlateKnown(int mover) => IsColumnKnown(mover, Direction.Left) && IsColumnKnown(mover, Direction.Right);

    public bool IsFullyKnown => UnknownCount == 0;

    /// <summary>Number of entries whose value is not determined.</summary>
    public int UnknownCount => _cells.Count(c => FromFlag(c) is null);

    /// <summary>Sum of possible values over all entries minus one each; 0 = fully known. Strictly decreases when knowledge is gained.</summary>
    public int Uncertainty => _cells.Sum(c => System.Numerics.BitOperations.PopCount((uint)c) - 1);

    /// <summary>Smallest possible effect.</summary>
    public int MinEffect(Direction direction, int mover, int target)
    {
        var v = GetPossible(direction, mover, target);
        return (v & LinkValues.Minus) != 0 ? -1 : (v & LinkValues.Zero) != 0 ? 0 : 1;
    }

    /// <summary>Largest possible effect.</summary>
    public int MaxEffect(Direction direction, int mover, int target)
    {
        var v = GetPossible(direction, mover, target);
        return (v & LinkValues.Plus) != 0 ? 1 : (v & LinkValues.Zero) != 0 ? 0 : -1;
    }

    /// <summary>Effect used for predictions: the known value, else 0 when still possible, else the smallest possible.</summary>
    public int NominalEffect(Direction direction, int mover, int target)
    {
        var v = GetPossible(direction, mover, target);
        var known = FromFlag(v);
        if (known is not null) return known.Value;
        return (v & LinkValues.Zero) != 0 ? 0 : MinEffect(direction, mover, target);
    }

    /// <summary>
    /// Predicted state after the move (uncertain entries use <see cref="NominalEffect"/>),
    /// or null when the prediction pushes any plate outside 0..6.
    /// </summary>
    public LockState? Apply(LockState state, Move move)
    {
        ArgumentNullException.ThrowIfNull(state);
        CheckState(state, move);
        var p = state.ToArray();
        for (var t = 0; t < PlateCount; t++)
        {
            p[t] += NominalEffect(move.Direction, move.Plate, t);
            if (p[t] < 0 || p[t] >= LockConstants.HoleCount) return null;
        }
        return new LockState(p);
    }

    /// <summary>True when no possible value of any entry of the move's column can push a plate outside 0..6.</summary>
    public bool IsCertainlySafe(LockState state, Move move)
    {
        ArgumentNullException.ThrowIfNull(state);
        CheckState(state, move);
        for (var t = 0; t < PlateCount; t++)
        {
            if (state[t] + MinEffect(move.Direction, move.Plate, t) < 0) return false;
            if (state[t] + MaxEffect(move.Direction, move.Plate, t) >= LockConstants.HoleCount) return false;
        }
        return true;
    }

    /// <summary>True when every possible value of some entry pushes a plate outside 0..6 (the move is known to strain/block).</summary>
    public bool IsCertainlyBlocked(LockState state, Move move)
    {
        ArgumentNullException.ThrowIfNull(state);
        CheckState(state, move);
        for (var t = 0; t < PlateCount; t++)
        {
            if (state[t] + MaxEffect(move.Direction, move.Plate, t) < 0) return true;
            if (state[t] + MinEffect(move.Direction, move.Plate, t) >= LockConstants.HoleCount) return true;
        }
        return false;
    }

    /// <summary>
    /// Multi-line table, one row per mover: "P0  L: [ * +1  .  ? ]  R: [ * -1  .  ? ]".
    /// '*' = the mover itself, '.' = no effect, '?' = unknown, "0+" / "0-" / "+-" = partially known.
    /// </summary>
    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append("Links (mover -> effect on P0..P").Append(PlateCount - 1).Append("), unknown entries: ").Append(UnknownCount);
        for (var m = PlateCount - 1; m >= 0; m--)
        {
            sb.AppendLine();
            sb.Append('P').Append(m).Append("  L: [");
            AppendColumn(sb, Direction.Left, m);
            sb.Append(" ]  R: [");
            AppendColumn(sb, Direction.Right, m);
            sb.Append(" ]");
        }
        return sb.ToString();
    }

    private void AppendColumn(StringBuilder sb, Direction d, int mover)
    {
        for (var t = 0; t < PlateCount; t++)
        {
            sb.Append(' ');
            if (t == mover) { sb.Append(" *"); continue; }
            sb.Append(GetPossible(d, mover, t) switch
            {
                LinkValues.Minus => "-1",
                LinkValues.Zero => " .",
                LinkValues.Plus => "+1",
                LinkValues.Zero | LinkValues.Plus => "0+",
                LinkValues.Zero | LinkValues.Minus => "0-",
                LinkValues.Minus | LinkValues.Plus => "+-",
                _ => " ?",
            });
        }
    }

    public static LinkValues ToFlag(int value) => value switch
    {
        -1 => LinkValues.Minus,
        0 => LinkValues.Zero,
        1 => LinkValues.Plus,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Link effect must be -1, 0 or +1."),
    };

    public static int? FromFlag(LinkValues v) => v switch
    {
        LinkValues.Minus => -1,
        LinkValues.Zero => 0,
        LinkValues.Plus => 1,
        _ => null,
    };

    private void CheckState(LockState state, Move move)
    {
        if (state.PlateCount != PlateCount) throw new ArgumentException("Plate count of state and link model differ.");
        if (move.Plate < 0 || move.Plate >= PlateCount) throw new ArgumentOutOfRangeException(nameof(move));
    }

    private int Index(Direction d, int mover, int target) => Index(d == Direction.Left ? 0 : 1, mover, target);

    private int Index(int dirIndex, int mover, int target)
    {
        if ((uint)mover >= (uint)PlateCount) throw new ArgumentOutOfRangeException(nameof(mover));
        if ((uint)target >= (uint)PlateCount) throw new ArgumentOutOfRangeException(nameof(target));
        return (dirIndex * PlateCount + mover) * PlateCount + target;
    }
}
