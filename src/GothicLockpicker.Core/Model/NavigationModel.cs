using GothicLockpicker.Core.Abstractions;

namespace GothicLockpicker.Core.Model;

/// <summary>
/// How the plate-selection keys behave in the game (learned by navigation calibration).
/// </summary>
/// <param name="SelectUpDelta">Change of the selected plate index caused by <see cref="GameKey.SelectUp"/>: +1 or -1.</param>
/// <param name="Wraps">Selection wraps around between the top and bottom plate.</param>
public sealed record NavigationModel(int SelectUpDelta = 1, bool Wraps = false)
{
    public static NavigationModel Default { get; } = new();

    /// <summary>Key presses needed to go from plate <paramref name="from"/> to <paramref name="to"/>.</summary>
    public int Distance(int from, int to, int plateCount) => SwitchCost(from, to, plateCount, Wraps);

    /// <summary>Switch distance |i-j|, or the circular distance when <paramref name="wraps"/>.</summary>
    public static int SwitchCost(int from, int to, int plateCount, bool wraps)
    {
        var d = Math.Abs(to - from);
        return wraps ? Math.Min(d, plateCount - d) : d;
    }

    /// <summary>Key that changes the selected index by <paramref name="step"/> (+1 or -1).</summary>
    public GameKey KeyForStep(int step) => step == SelectUpDelta ? GameKey.SelectUp : GameKey.SelectDown;

    /// <summary>Index change caused by a selection key.</summary>
    public int StepOf(GameKey key) => key switch
    {
        GameKey.SelectUp => SelectUpDelta,
        GameKey.SelectDown => -SelectUpDelta,
        _ => 0,
    };

    /// <summary>Shortest key sequence that changes the selection from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public IReadOnlyList<GameKey> KeysToSelect(int from, int to, int plateCount)
    {
        if (from == to) return Array.Empty<GameKey>();
        int step, count;
        if (!Wraps)
        {
            step = Math.Sign(to - from);
            count = Math.Abs(to - from);
        }
        else
        {
            var forward = ((to - from) % plateCount + plateCount) % plateCount; // presses of +1
            var backward = plateCount - forward;
            if (forward <= backward) { step = 1; count = forward; }
            else { step = -1; count = backward; }
        }
        var key = KeyForStep(step);
        var keys = new GameKey[count];
        Array.Fill(keys, key);
        return keys;
    }
}
