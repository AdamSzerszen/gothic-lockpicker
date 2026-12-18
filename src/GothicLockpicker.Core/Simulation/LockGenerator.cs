using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;
using GothicLockpicker.Core.Solving;

namespace GothicLockpicker.Core.Simulation;

/// <summary>Parameters of <see cref="LockGenerator"/>.</summary>
public sealed record LockGeneratorOptions
{
    /// <summary>Probability that an off-diagonal link entry is non-zero.</summary>
    public double LinkDensity { get; init; } = 0.3;

    /// <summary>Generate the Right matrix independently instead of mirroring Left.</summary>
    public bool Asymmetric { get; init; }

    /// <summary>Random moves applied from the solved state to scramble the lock.</summary>
    public int ScrambleMoves { get; init; } = 30;

    /// <summary>Maximum generation attempts before giving up.</summary>
    public int MaxAttempts { get; init; } = 200;

    public EdgePolicy EdgePolicy { get; init; } = EdgePolicy.BlockWholeMove;
    public bool SelectionWraps { get; init; }
    public int SelectUpDelta { get; init; } = 1;
    public bool CloseWhenSolved { get; init; }
    public int StrainsBeforeBreak { get; init; } = 2;
    public bool ResetOnBreak { get; init; }
    /// <summary>Randomise the initially selected plate.</summary>
    public bool RandomInitialSelection { get; init; } = true;
}

/// <summary>Generates random solvable locks.</summary>
public static class LockGenerator
{
    /// <summary>
    /// Random links, then a random walk of valid moves from the solved state; the result is accepted only if the
    /// solver finds a solution under the strict "never leave 0..6" rule (so it is solvable without strain) and it is not solved.
    /// </summary>
    public static LockSimulatorConfig GenerateSolvable(Random rng, int plateCount, LockGeneratorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rng);
        options ??= new LockGeneratorOptions();
        if (plateCount < LockConstants.MinPlates || plateCount > LockConstants.MaxPlates) throw new ArgumentOutOfRangeException(nameof(plateCount));
        var solver = LockSolver.Shared;
        for (var attempt = 0; attempt < options.MaxAttempts; attempt++)
        {
            var left = RandomMatrix(rng, plateCount, options.LinkDensity);
            var right = options.Asymmetric ? RandomMatrix(rng, plateCount, options.LinkDensity) : null;
            var probe = new LockSimulatorConfig { InitialPositions = Enumerable.Repeat(LockConstants.Center, plateCount).ToArray(), LeftEffects = left, RightEffects = right };
            var links = probe.ToLinkModel();

            var state = LockState.Solved(plateCount);
            for (var s = 0; s < options.ScrambleMoves; s++)
            {
                var move = new Move(rng.Next(plateCount), rng.Next(2) == 0 ? Direction.Left : Direction.Right);
                var next = links.Apply(state, move);
                if (next is not null) state = next;
            }
            if (state.IsSolved) continue;
            if (plateCount > 1 && state.Positions.Count(p => p == LockConstants.Center) == plateCount - 1 && rng.Next(3) != 0) continue; // too trivial
            var sel = options.RandomInitialSelection ? rng.Next(plateCount) : 0;
            if (solver.Solve(state, sel, links, new SolverOptions { SelectionWraps = options.SelectionWraps, UncertainMovePenalty = 0 }) is null) continue;

            return probe with
            {
                InitialPositions = state.ToArray(),
                EdgePolicy = options.EdgePolicy,
                SelectionWraps = options.SelectionWraps,
                SelectUpDelta = options.SelectUpDelta,
                CloseWhenSolved = options.CloseWhenSolved,
                StrainsBeforeBreak = options.StrainsBeforeBreak,
                ResetOnBreak = options.ResetOnBreak,
                InitialSelectedPlate = sel,
            };
        }
        throw new InvalidOperationException($"Could not generate a solvable {plateCount}-plate lock in {options.MaxAttempts} attempts.");
    }

    private static int[,] RandomMatrix(Random rng, int n, double density)
    {
        var m = new int[n, n];
        for (var i = 0; i < n; i++)
        for (var j = 0; j < n; j++)
        {
            if (i == j) continue;
            if (rng.NextDouble() < density) m[i, j] = rng.Next(2) == 0 ? -1 : 1;
        }
        return m;
    }
}
