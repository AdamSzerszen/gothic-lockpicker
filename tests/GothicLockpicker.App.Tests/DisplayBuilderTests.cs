using GothicLockpicker.App.ViewModels;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Core.Model;

namespace GothicLockpicker.App.Tests;

public sealed class DisplayBuilderTests
{
    [Fact]
    public void Plates_are_listed_top_to_bottom_with_pin_and_center()
    {
        var detection = new DetectionResult { MinigameVisible = true, Positions = [0, 3, 6], SelectedPlate = 1 };
        var rows = DisplayBuilder.BuildPlates(detection);

        Assert.Equal(["3", "2", "1"], rows.Select(r => r.Label));
        Assert.True(rows[1].IsSelected);
        Assert.True(rows[1].IsCentered);
        Assert.All(rows, r => Assert.Equal(LockConstants.HoleCount, r.Slots.Count));
        Assert.True(rows[0].Slots[6].IsPin);
        Assert.True(rows[2].Slots[0].IsPin);
        Assert.All(rows, r => Assert.True(r.Slots[LockConstants.Center].IsCenter));
    }

    [Fact]
    public void Invisible_detection_has_no_rows()
    {
        Assert.Empty(DisplayBuilder.BuildPlates(DetectionResult.NotVisible()));
        Assert.Empty(DisplayBuilder.BuildPlates(null));
    }

    [Fact]
    public void Link_matrix_shows_known_and_unknown_entries()
    {
        var links = new LinkModel(3);
        links.SetEffect(Direction.Left, 0, 1, 1);
        links.SetEffect(Direction.Left, 0, 2, 0);

        var rows = DisplayBuilder.BuildLinks(links, Direction.Left);

        Assert.Equal(["3", "2", "1"], rows.Select(r => r.Label));
        var mover0 = rows[2];
        Assert.True(mover0.Cells[0].IsSelf);
        Assert.Equal("+1", mover0.Cells[1].Text);
        Assert.Equal("·", mover0.Cells[2].Text);
        Assert.Equal("?", rows[0].Cells[0].Text);
        Assert.Equal(["1", "2", "3"], DisplayBuilder.BuildLinkHeader(links));
    }

    [Fact]
    public void Plan_is_formatted_with_arrows()
    {
        Assert.Equal("1←  3→", DisplayBuilder.FormatPlan([new Move(0, Direction.Left), new Move(2, Direction.Right)]));
        Assert.Equal(string.Empty, DisplayBuilder.FormatPlan([]));
    }
}
