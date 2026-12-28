using Xunit;

namespace QuickLook.Next.App;

public sealed class ImageViewLinkTests
{
    private readonly ImageViewState _left = new();
    private readonly ImageViewState _right = new();
    private readonly ImageViewLink _link;

    public ImageViewLinkTests() => _link = new ImageViewLink(_left, _right);

    private void Show((double Width, double Height) left, (double Width, double Height) right)
    {
        _left.SetSource(left.Width, left.Height);
        _right.SetSource(right.Width, right.Height);
        _left.SetViewport(600, 600, 1.5);
        _right.SetViewport(600, 600, 1.5);
        _link.Reset();
    }

    private void AssertSamePart()
    {
        Assert.Equal(_left.Center.X, _right.Center.X, precision: 6);
        Assert.Equal(_left.Center.Y, _right.Center.Y, precision: 6);
    }

    [Fact]
    public void Images_of_one_size_stay_pixel_for_pixel_the_same_whichever_is_moved()
    {
        Show((6000, 4000), (6000, 4000));
        _left.ZoomBy(3, 120, 40);
        _link.Follow(leftMoved: true);
        Assert.Equal(_left.Layout(), _right.Layout());

        _left.SetScale(1);
        _link.Follow(leftMoved: true);
        Assert.Equal(1, _right.Scale);
        _right.SetPan(-333, 212);
        _link.Follow(leftMoved: false);
        Assert.Equal(1, _left.Scale);
        AssertSamePart();
        Assert.NotEqual(0.5, _left.Center.X);

        _right.Fit();
        _link.Follow(leftMoved: false);
        Assert.True(_left.IsFit);
    }

    [Fact]
    public void A_smaller_copy_of_the_same_photo_shows_the_same_scene()
    {
        // 4001 instead of 4000 is what a resize leaves behind.
        Show((6000, 4001), (3000, 2000));
        _left.SetScale(1);
        _link.Follow(leftMoved: true);
        Assert.Equal(2, _right.Scale, precision: 6);
        _right.ZoomBy(1.15, 10, 20);
        _link.Follow(leftMoved: false);
        Assert.Equal(1.15, _left.Scale, precision: 6);
        AssertSamePart();
    }

    [Fact]
    public void Images_of_different_shapes_zoom_from_their_fitted_views_and_share_the_percentages()
    {
        Show((6000, 4000), (3000, 4500));
        double fit = _right.FitScale;
        _left.ZoomBy(1.3);
        _link.Follow(leftMoved: true);
        Assert.Equal(fit * 1.3, _right.Scale, precision: 6);

        _left.SetScale(1);
        _link.Follow(leftMoved: true);
        Assert.Equal(1, _right.Scale, precision: 6);
        _left.ZoomBy(1.15);
        _link.Follow(leftMoved: true);
        Assert.Equal(1.15, _right.Scale, precision: 6);
    }

    [Fact]
    public void An_image_moved_on_its_own_keeps_the_difference_until_both_fit_again()
    {
        Show((6000, 4000), (6000, 4000));
        _left.SetScale(1);
        _link.Follow(leftMoved: true);
        _right.SetPan(-300, 150);
        _link.Adjust();
        Assert.Equal((0.5, 0.5), _left.Center);
        (double x, double y) = _right.Center;

        _left.SetPan(-150, 0);
        _link.Follow(leftMoved: true);
        Assert.Equal(_left.Center.X - 0.5, _right.Center.X - x, precision: 6);
        Assert.Equal(y, _right.Center.Y, precision: 6);
        _right.SetPan(0, 0);
        _link.Follow(leftMoved: false);
        Assert.Equal(1 - x, _left.Center.X, precision: 6);

        _left.Fit();
        _link.Follow(leftMoved: true);
        _left.SetScale(1);
        _link.Follow(leftMoved: true);
        AssertSamePart();
    }

    [Fact]
    public void Zooming_one_image_on_its_own_from_the_fitted_view_is_kept_too()
    {
        Show((6000, 4000), (6000, 4000));
        _right.ZoomBy(2);
        _link.Adjust();
        _left.ZoomBy(1.5);
        _link.Follow(leftMoved: true);
        Assert.Equal(2 * _left.Scale, _right.Scale, precision: 6);
    }

    [Fact]
    public void Turning_one_turns_both_and_keeps_an_earlier_difference()
    {
        _left.SetSource(6000, 4000);
        _left.Rotate(1);
        Show((6000, 4000), (4000, 6000));
        _left.Rotate(1);
        _link.Follow(leftMoved: true);
        Assert.Equal(1, _right.QuarterTurns);
        _right.Rotate(-1);
        _link.Follow(leftMoved: false);
        Assert.Equal(1, _left.QuarterTurns);
    }

    [Fact]
    public void A_new_right_image_takes_the_view_of_the_left_one()
    {
        Show((6000, 4000), (6000, 4000));
        _left.SetScale(1);
        _left.SetPan(200, 100);
        _link.Follow(leftMoved: true);
        _right.SetPan(0, 0);
        _link.Adjust();

        _right.Fit();
        _right.SetSource(6000, 4000);
        _link.Reset();
        _link.Follow(leftMoved: true);
        Assert.Equal(1, _right.Scale);
        AssertSamePart();
    }

    [Fact]
    public void A_missing_image_changes_nothing()
    {
        _left.SetSource(6000, 4000);
        _left.SetViewport(600, 600, 1);
        _left.SetScale(1);
        _link.Reset();
        _link.Follow(leftMoved: true);
        _link.Follow(leftMoved: false);
        _link.Adjust();
        Assert.True(_right.IsFit);
        Assert.Equal(1, _left.Scale);
    }
}
