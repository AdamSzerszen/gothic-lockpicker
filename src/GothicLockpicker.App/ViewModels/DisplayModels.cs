using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;

namespace GothicLockpicker.App.ViewModels;

/// <summary>One of the 7 holes of a plate row.</summary>
public sealed record SlotModel(bool IsPin, bool IsCenter);

/// <summary>One plate of the last detection (index 0 = bottom plate, shown as "1").</summary>
public sealed record PlateRowModel(int Index, string Label, int Position, bool IsSelected, bool IsCentered, IReadOnlyList<SlotModel> Slots);

/// <summary>One row (mover plate) of a link matrix.</summary>
public sealed record LinkRowModel(string Label, IReadOnlyList<LinkCellModel> Cells);

/// <summary>One cell of a link matrix: "+1", "−1", "·" (no effect), "?" (unknown), "■" (the mover itself), "0/+"...</summary>
public sealed record LinkCellModel(string Text, bool IsKnown, bool IsSelf, bool IsEffect);

/// <summary>Pure conversions from Core models to display models (unit-testable, no WPF).</summary>
public static class DisplayBuilder
{
    /// <summary>Rows top-to-bottom as on screen (highest index first).</summary>
    public static IReadOnlyList<PlateRowModel> BuildPlates(DetectionResult? detection)
    {
        if (detection is not { MinigameVisible: true } || detection.Positions.Count == 0) return [];
        var rows = new List<PlateRowModel>(detection.Positions.Count);
        for (var i = detection.Positions.Count - 1; i >= 0; i--)
        {
            var pos = detection.Positions[i];
            var slots = new SlotModel[LockConstants.HoleCount];
            for (var h = 0; h < slots.Length; h++) slots[h] = new SlotModel(h == pos, h == LockConstants.Center);
            rows.Add(new PlateRowModel(i, (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), pos,
                i == detection.SelectedPlate, pos == LockConstants.Center, slots));
        }
        return rows;
    }

    /// <summary>Header labels of the target columns ("1".."n").</summary>
    public static IReadOnlyList<string> BuildLinkHeader(LinkModel? links) =>
        links is null ? [] : Enumerable.Range(0, links.PlateCount).Select(t => (t + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();

    /// <summary>Matrix for one direction; rows = moved plate (top = highest index), columns = affected plate.</summary>
    public static IReadOnlyList<LinkRowModel> BuildLinks(LinkModel? links, Direction direction)
    {
        if (links is null) return [];
        var n = links.PlateCount;
        var rows = new List<LinkRowModel>(n);
        for (var m = n - 1; m >= 0; m--)
        {
            var cells = new LinkCellModel[n];
            for (var t = 0; t < n; t++)
            {
                if (t == m)
                {
                    cells[t] = new LinkCellModel("■", true, true, false);
                    continue;
                }
                var possible = links.GetPossible(direction, m, t);
                cells[t] = possible switch
                {
                    LinkValues.Minus => new LinkCellModel("−1", true, false, true),
                    LinkValues.Zero => new LinkCellModel("·", true, false, false),
                    LinkValues.Plus => new LinkCellModel("+1", true, false, true),
                    LinkValues.Zero | LinkValues.Plus => new LinkCellModel("0/+", false, false, false),
                    LinkValues.Zero | LinkValues.Minus => new LinkCellModel("0/−", false, false, false),
                    LinkValues.Minus | LinkValues.Plus => new LinkCellModel("±", false, false, false),
                    _ => new LinkCellModel("?", false, false, false),
                };
            }
            rows.Add(new LinkRowModel((m + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), cells));
        }
        return rows;
    }

    /// <summary>"2←  2←  1→" (plates 1-based, arrows for the direction).</summary>
    public static string FormatPlan(IReadOnlyList<Move>? plan)
    {
        if (plan is null || plan.Count == 0) return string.Empty;
        const int max = 40;
        var parts = plan.Take(max).Select(m => $"{m.Plate + 1}{(m.Direction == Direction.Left ? "←" : "→")}");
        var text = string.Join("  ", parts);
        return plan.Count > max ? text + "  …" : text;
    }
}
