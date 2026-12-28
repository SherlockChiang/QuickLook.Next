using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ImageViewStateTests
{
    private static ImageViewState Create(double width, double height, double viewWidth, double viewHeight, double dpi = 1)
    {
        var state = new ImageViewState();
        state.SetSource(width, height);
        state.SetViewport(viewWidth, viewHeight, dpi);
        return state;
    }

    [Theory]
    [InlineData(6000, 4000, 1)]
    [InlineData(4000, 6000, 1.25)]
    [InlineData(254, 654, 1.5)]
    [InlineData(1001, 333, 1.75)]
    public void Only_an_image_larger_than_the_view_can_pan(double width, double height, double dpi)
    {
        ImageViewState state = Create(width, height, 1001, 333, dpi);
        Assert.False(state.CanPan);

        state.SetScale(Math.Max(1001 * dpi / width, 333 * dpi / height) * 1.1);
        Assert.True(state.CanPan);

        state.Fit();
        state.Rotate(1);
        Assert.False(state.CanPan);
        Assert.False(new ImageViewState().CanPan);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void One_hundred_percent_puts_each_source_pixel_on_one_aligned_screen_pixel(double dpi)
    {
        ImageViewState state = Create(6000, 4000, 1001, 701, dpi);
        state.SetScale(1);
        state.SetPan(13.37, -21.9);
        ImageViewLayout layout = state.Layout();

        Assert.Equal(6000, layout.Width * dpi, precision: 6);
        Assert.Equal(4000, layout.Height * dpi, precision: 6);
        Assert.Equal(Math.Round(layout.Left * dpi), layout.Left * dpi, precision: 6);
        Assert.Equal(Math.Round(layout.Top * dpi), layout.Top * dpi, precision: 6);
    }

    [Fact]
    public void Fit_follows_the_viewport_but_a_zoomed_scale_does_not()
    {
        ImageViewState state = Create(6000, 4000, 600, 600);
        Assert.Equal(0.1, state.Scale, precision: 9);
        state.SetViewport(1200, 1200, 1);
        Assert.Equal(0.2, state.Scale, precision: 9);

        state.SetScale(1);
        state.SetViewport(600, 600, 1);
        Assert.Equal(1, state.Scale);
        Assert.False(state.IsFit);
        state.Fit();
        Assert.Equal(0.1, state.Scale, precision: 9);
    }

    [Fact]
    public void Zoom_keeps_the_point_under_the_pointer()
    {
        ImageViewState state = Create(4000, 3000, 800, 600);
        state.SetScale(0.5);
        state.SetPan(40, -30);
        ImageViewLayout before = state.Layout();
        double sourceX = (300 - before.Left) / before.Width, sourceY = (200 - before.Top) / before.Height;

        state.ZoomBy(1.15, 300, 200);
        ImageViewLayout after = state.Layout();
        Assert.InRange((sourceX * after.Width) + after.Left, 299, 301);
        Assert.InRange((sourceY * after.Height) + after.Top, 199, 201);
    }

    [Fact]
    public void Pan_stops_at_the_image_edge_and_a_later_gesture_starts_there()
    {
        ImageViewState state = Create(1000, 1000, 400, 400);
        state.SetScale(1);
        state.SetPan(5000, -5000);
        Assert.Equal((300, -300), state.Pan);
        ImageViewLayout layout = state.Layout();
        Assert.Equal((0, -600), (layout.Left, layout.Top));
        // Images smaller than the window stay centred.
        state.SetScale(0.2);
        state.SetPan(50, 50);
        Assert.Equal((0, 0), state.Pan);
    }

    [Fact]
    public void Animated_frames_are_not_enlarged_by_the_fitted_view()
    {
        var state = new ImageViewState { MaxFitDipScale = 0.5 };
        state.SetSource(400, 200);
        state.SetViewport(2000, 2000, 1.5);
        // Frames were halved for playback, so the fitted view shows at most one DIP per frame pixel.
        Assert.Equal(200, state.Layout().Width, precision: 6);
    }

    [Fact]
    public void Rotation_swaps_the_box_fits_again_and_keeps_the_centre()
    {
        ImageViewState state = Create(6000, 3000, 600, 600);
        state.Rotate(1);
        ImageViewLayout fitted = state.Layout();
        Assert.Equal((300, 600), (fitted.Width, fitted.Height));

        state.Rotate(-1);
        Assert.Equal(0, state.QuarterTurns);
        state.SetScale(1);
        state.SetPan(200, -100);
        var (left, top, right, bottom) = state.VisibleSource();
        var centre = ((left + right) / 2, (top + bottom) / 2);
        for (int turn = 1; turn <= 4; turn++)
        {
            state.Rotate(1);
            var (l, t, r, b) = state.VisibleSource();
            Assert.Equal(centre.Item1, (l + r) / 2, precision: 3);
            Assert.Equal(centre.Item2, (t + b) / 2, precision: 3);
        }
        Assert.Equal(0, state.QuarterTurns);
        state.ResetRotation();
    }

    [Theory]
    // The top-left of the screen shows these source corners after a clockwise turn.
    [InlineData(0, 0.0, 0.0)]
    [InlineData(1, 0.0, 1.0)]
    [InlineData(2, 1.0, 1.0)]
    [InlineData(3, 1.0, 0.0)]
    public void Visible_source_is_reported_in_unrotated_coordinates(int turns, double cornerX, double cornerY)
    {
        ImageViewState state = Create(1000, 1000, 100, 100);
        state.Rotate(turns);
        state.SetScale(1);
        state.SetPan(10_000, 10_000); // Drag to the top-left corner of the turned image.
        var (left, top, right, bottom) = state.VisibleSource();
        Assert.Equal(0.1, right - left, precision: 6);
        Assert.Equal(0.1, bottom - top, precision: 6);
        Assert.Equal(cornerX, cornerX == 0 ? left : right, precision: 6);
        Assert.Equal(cornerY, cornerY == 0 ? top : bottom, precision: 6);
    }

    [Fact]
    public void Kept_view_shows_the_same_place_even_before_the_window_has_its_new_size()
    {
        ImageViewState first = Create(6000, 4000, 1000, 700);
        Assert.Null(first.Capture());
        first.SetScale(1);
        first.SetPan(900, -650);
        ImageViewSnapshot snapshot = Assert.IsType<ImageViewSnapshot>(first.Capture());
        var expected = first.VisibleSource();

        ImageViewState next = Create(6000, 4000, 6000, 6000); // Nothing to pan in the old window.
        next.Restore(snapshot);
        next.Layout();
        next.SetViewport(1000, 700, 1);
        var actual = next.VisibleSource();
        Assert.Equal(1, next.Scale);
        Assert.Equal(expected.Left, actual.Left, precision: 3);
        Assert.Equal(expected.Top, actual.Top, precision: 3);
    }

    [Fact]
    public void Invalid_numbers_never_reach_the_layout()
    {
        var state = new ImageViewState();
        state.SetSource(double.NaN, 100);
        state.SetViewport(double.NaN, -5, 0);
        state.SetScale(double.NaN);
        state.ZoomBy(double.PositiveInfinity);
        state.ZoomBy(0);
        Assert.False(state.HasImage);
        state.SetSource(100, 100);
        state.SetScale(double.NaN);
        state.SetPan(double.NaN, double.PositiveInfinity);
        state.Restore(new ImageViewSnapshot(double.NaN, 0, 0));
        ImageViewLayout layout = state.Layout();
        Assert.True(double.IsFinite(layout.Left + layout.Top + layout.Width + layout.Height));
    }
}
