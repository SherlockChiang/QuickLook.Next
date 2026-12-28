namespace QuickLook.Next.App;

/// <summary>
/// The press on an image that is shown whole. There is nothing to pan, so moving it takes the file along.
/// </summary>
internal sealed class ImageFileDrag
{
    private const double Threshold = 8;
    private (uint Pointer, double X, double Y)? _press;

    public void Begin(uint pointer, double x, double y) => _press = (pointer, x, y);

    /// <summary>True once per press, as soon as it is more than a click.</summary>
    public bool TryStart(uint pointer, double x, double y)
    {
        if (_press is not { } press || press.Pointer != pointer
            || Math.Max(Math.Abs(x - press.X), Math.Abs(y - press.Y)) < Threshold)
            return false;
        _press = null;
        return true;
    }

    public void End() => _press = null;
}
