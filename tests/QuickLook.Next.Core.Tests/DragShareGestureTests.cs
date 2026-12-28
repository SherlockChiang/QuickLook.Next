using Xunit;

namespace QuickLook.Next.App;

public sealed class DragShareGestureTests
{
    private const double TrayBottom = 136;

    private static DragShareGesture After(params double[] path)
    {
        var gesture = new DragShareGesture();
        foreach (double y in path)
            gesture.Move(y, inside: true, TrayBottom);
        return gesture;
    }

    [Fact]
    public void A_rising_drag_is_offered_the_tray_and_shares_only_up_there()
    {
        DragShareGesture gesture = After(400, 370);
        Assert.False(gesture.Offered);

        gesture.Move(360, true, TrayBottom);
        Assert.True(gesture.Offered);
        Assert.False(gesture.Armed);

        gesture.Move(TrayBottom, true, TrayBottom);
        Assert.False(gesture.Armed);
        gesture.Move(TrayBottom - 1, true, TrayBottom);
        Assert.True(gesture.Armed);
        gesture.Move(2, true, TrayBottom);
        Assert.True(gesture.Armed);
    }

    [Fact]
    public void A_drag_that_does_not_rise_never_shares()
    {
        Assert.False(After(400, 500, 700).Offered);
        // Pressed at the top already, such as on the badge in the title bar.
        DragShareGesture atTop = After(26, 24, 60, 120);
        Assert.False(atTop.Offered);
        Assert.False(atTop.Armed);
        // Down and up again is a choice.
        atTop.Move(60, true, TrayBottom);
        Assert.True(atTop.Armed);
    }

    [Fact]
    public void Coming_back_down_takes_the_offer_away_without_flicker()
    {
        DragShareGesture gesture = After(400, 360, 375);
        Assert.True(gesture.Offered);

        gesture.Move(385, true, TrayBottom);
        Assert.False(gesture.Offered);
        gesture.Move(375, true, TrayBottom);
        Assert.False(gesture.Offered);
    }

    [Fact]
    public void Another_window_or_leaving_ends_the_offer()
    {
        DragShareGesture gesture = After(400, 100);
        Assert.True(gesture.Armed);

        gesture.Move(100, inside: false, TrayBottom);
        Assert.False(gesture.Offered);
        Assert.False(gesture.Armed);

        gesture.Move(100, inside: true, TrayBottom);
        Assert.True(gesture.Armed);
    }
}
