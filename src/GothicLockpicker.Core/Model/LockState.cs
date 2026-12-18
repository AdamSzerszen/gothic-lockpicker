using System.Collections.ObjectModel;
using GothicLockpicker.Core.Abstractions;

namespace GothicLockpicker.Core.Model;

/// <summary>
/// Immutable pin layout of a lock: one position (0..6) per plate, index 0 = bottom plate.
/// Can be encoded to a compact base-7 integer (plate 0 = least significant digit).
/// </summary>
public sealed class LockState : IEquatable<LockState>
{
    private static readonly int[] Pow7 = BuildPowers();

    private readonly int[] _positions;

    public LockState(IEnumerable<int> positions)
    {
        ArgumentNullException.ThrowIfNull(positions);
        _positions = positions.ToArray();
        if (_positions.Length < LockConstants.MinPlates || _positions.Length > LockConstants.MaxPlates)
            throw new ArgumentException($"Plate count must be {LockConstants.MinPlates}..{LockConstants.MaxPlates}, got {_positions.Length}.", nameof(positions));
        foreach (var p in _positions)
        {
            if (p < 0 || p >= LockConstants.HoleCount)
                throw new ArgumentException($"Position {p} is outside 0..{LockConstants.HoleCount - 1}.", nameof(positions));
        }
        Positions = new ReadOnlyCollection<int>(_positions);
    }

    public LockState(params int[] positions) : this((IEnumerable<int>)positions)
    {
    }

    /// <summary>Positions per plate (index 0 = bottom).</summary>
    public IReadOnlyList<int> Positions { get; }

    public int PlateCount => _positions.Length;

    public int this[int plate] => _positions[plate];

    /// <summary>All pins are at the center hole.</summary>
    public bool IsSolved => _positions.All(p => p == LockConstants.Center);

    /// <summary>Number of distinct states for a lock with <paramref name="plateCount"/> plates (7^n).</summary>
    public static int StateCount(int plateCount) => Pow7[plateCount];

    /// <summary>7^<paramref name="exponent"/>.</summary>
    public static int Power7(int exponent) => Pow7[exponent];

    public static LockState Solved(int plateCount) =>
        new(Enumerable.Repeat(LockConstants.Center, plateCount));

    /// <summary>Base-7 code of the solved state for <paramref name="plateCount"/> plates.</summary>
    public static int SolvedCode(int plateCount)
    {
        var code = 0;
        for (var i = 0; i < plateCount; i++) code += LockConstants.Center * Pow7[i];
        return code;
    }

    public int Encode()
    {
        var code = 0;
        for (var i = 0; i < _positions.Length; i++) code += _positions[i] * Pow7[i];
        return code;
    }

    public static LockState Decode(int code, int plateCount)
    {
        if (plateCount < LockConstants.MinPlates || plateCount > LockConstants.MaxPlates)
            throw new ArgumentOutOfRangeException(nameof(plateCount));
        if (code < 0 || code >= Pow7[plateCount])
            throw new ArgumentOutOfRangeException(nameof(code));
        var p = new int[plateCount];
        for (var i = 0; i < plateCount; i++)
        {
            p[i] = code % LockConstants.HoleCount;
            code /= LockConstants.HoleCount;
        }
        return new LockState(p);
    }

    /// <summary>Copy with one plate changed.</summary>
    public LockState With(int plate, int position)
    {
        var p = (int[])_positions.Clone();
        p[plate] = position;
        return new LockState(p);
    }

    /// <summary>Builds a state from a visible detection; null if the detection is not visible or has invalid positions.</summary>
    public static LockState? FromDetection(DetectionResult detection)
    {
        ArgumentNullException.ThrowIfNull(detection);
        if (!detection.MinigameVisible) return null;
        var p = detection.Positions;
        if (p.Count < LockConstants.MinPlates || p.Count > LockConstants.MaxPlates) return null;
        foreach (var v in p)
            if (v < 0 || v >= LockConstants.HoleCount) return null;
        return new LockState(p);
    }

    public int[] ToArray() => (int[])_positions.Clone();

    public bool Equals(LockState? other) =>
        other is not null && _positions.AsSpan().SequenceEqual(other._positions);

    public override bool Equals(object? obj) => obj is LockState s && Equals(s);

    public override int GetHashCode() => Encode() ^ (PlateCount << 28);

    public static bool operator ==(LockState? a, LockState? b) => a is null ? b is null : a.Equals(b);
    public static bool operator !=(LockState? a, LockState? b) => !(a == b);

    /// <summary>E.g. "[3 1 4 3]" (bottom plate first).</summary>
    public override string ToString() => "[" + string.Join(' ', _positions) + "]";

    private static int[] BuildPowers()
    {
        var p = new int[LockConstants.MaxPlates + 1];
        p[0] = 1;
        for (var i = 1; i < p.Length; i++) p[i] = p[i - 1] * LockConstants.HoleCount;
        return p;
    }
}
