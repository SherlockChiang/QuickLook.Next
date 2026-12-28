namespace QuickLook.Next.App;

/// <summary>
/// Tells from the moves of a drag whether it goes for sharing. A drag that rises is offered the tray at the top
/// of the window, and only letting go up there shares. Any other drag never meets it.
/// </summary>
internal sealed class DragShareGesture
{
    private const double Rise = 40;
    private const double Hold = 16;
    private double _lowest = double.NegativeInfinity;

    public bool Offered { get; private set; }

    /// <summary>Letting go here shares.</summary>
    public bool Armed { get; private set; }

    /// <param name="y">The mouse, counted down from the top of the window.</param>
    /// <param name="inside">Whether the window is what the mouse points at.</param>
    /// <param name="trayBottom">Everything above belongs to the tray, as a rising drag easily overshoots it.</param>
    public void Move(double y, bool inside, double trayBottom)
    {
        if (!inside)
        {
            Offered = Armed = false;
            return;
        }
        _lowest = Math.Max(_lowest, y);
        Offered = _lowest - y >= (Offered ? Hold : Rise);
        Armed = Offered && y < trayBottom;
    }
}
