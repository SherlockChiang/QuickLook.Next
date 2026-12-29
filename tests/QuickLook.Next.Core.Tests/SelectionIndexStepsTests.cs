using Xunit;

namespace QuickLook.Next.App;

public sealed class SelectionIndexStepsTests
{
    private readonly SelectionIndexSteps _steps = new();

    [Fact]
    public void EscapeGivesTheFileUnderTheGridBack()
    {
        _steps.OpenGrid();
        Assert.Equal(IndexEscape.ShowFile, _steps.Escape());
        Assert.False(_steps.LeadsBack);
    }

    [Fact]
    public void EscapeFromAChosenFileLeadsToTheGridAndThenOut()
    {
        _steps.OpenGrid();
        _steps.OpenFile();
        Assert.True(_steps.LeadsBack);
        _steps.OpenGrid(ledBack: true);
        Assert.False(_steps.LeadsBack);
        Assert.Equal(IndexEscape.ClosePreview, _steps.Escape());
        // Another file from there leads back once more.
        _steps.OpenFile();
        Assert.True(_steps.LeadsBack);
    }

    [Fact]
    public void GridOpenedOverAChosenFileGivesItBackOnce()
    {
        _steps.OpenGrid();
        _steps.OpenFile();
        _steps.OpenGrid();
        Assert.Equal(IndexEscape.ShowFile, _steps.Escape());
        Assert.False(_steps.LeadsBack);
    }

    [Fact]
    public void AnotherSelectionForgetsTheWayBack()
    {
        _steps.OpenGrid();
        _steps.OpenFile();
        _steps.Reset();
        Assert.False(_steps.LeadsBack);
    }

    [Fact]
    public void TwoImagesArePickedInOrder()
    {
        _steps.OpenGrid(ledBack: true);
        _steps.SetPicking(true);
        Assert.False(_steps.Pick("b"));
        Assert.False(_steps.Pick("b"));
        Assert.Empty(_steps.Picks);
        Assert.True(_steps.Picking);
        Assert.False(_steps.Pick("c"));
        Assert.True(_steps.Pick("a"));
        Assert.Equal(["c", "a"], _steps.Picks);
        // Escape gives up the choice before it goes anywhere.
        Assert.Equal(IndexEscape.EndPicking, _steps.Escape());
        Assert.Empty(_steps.Picks);
        Assert.Equal(IndexEscape.ClosePreview, _steps.Escape());
    }
}
