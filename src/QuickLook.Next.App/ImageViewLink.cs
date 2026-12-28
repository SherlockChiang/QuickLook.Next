namespace QuickLook.Next.App;

/// <summary>
/// Keeps two images side by side on the same part. Images of the same shape show the same scene even
/// when one has more pixels; others zoom together from their fitted views and share the percentages of
/// the toolbar. Either image can also be moved on its own, and keeps that difference from then on.
/// </summary>
internal sealed class ImageViewLink(ImageViewState left, ImageViewState right)
{
    // Two exports of one photo can differ by a pixel after rounding.
    private const double ShapeTolerance = 0.01;

    // The right view relative to the left one.
    private double _ratio = 1;
    private (double X, double Y) _offset;
    private int _turns;
    private bool _adjusted;

    /// <summary>A new image on the right starts without the differences of the last one.</summary>
    public void Reset()
    {
        _offset = default;
        _adjusted = false;
        _turns = right.QuarterTurns - left.QuarterTurns;
    }

    /// <summary>Moves the other view after one of them.</summary>
    public void Follow(bool leftMoved)
    {
        (ImageViewState from, ImageViewState to) = leftMoved ? (left, right) : (right, left);
        if (!from.HasImage || !to.HasImage)
            return;
        to.Rotate(from.QuarterTurns + (leftMoved ? _turns : -_turns) - to.QuarterTurns);
        if (from.IsFit)
        {
            to.Fit();
            _offset = default;
            _adjusted = false;
            return;
        }

        if (!_adjusted)
        {
            if (SameShape)
                _ratio = left.ShownWidth / right.ShownWidth;
            else if (from.Scale is 0.5 or 1 or 2) // only a button of the toolbar gives exactly these
                _ratio = 1;
            else if (to.IsFit)
                _ratio = right.FitScale / left.FitScale;
        }
        double sign = leftMoved ? 1 : -1;
        (double x, double y) = from.Center;
        to.Restore(new ImageViewSnapshot(
            leftMoved ? from.Scale * _ratio : from.Scale / _ratio, x + sign * _offset.X, y + sign * _offset.Y));
    }

    /// <summary>One view was moved on its own: keep the difference.</summary>
    public void Adjust()
    {
        if (!left.HasImage || !right.HasImage)
            return;
        _ratio = right.Scale / left.Scale;
        _offset = (right.Center.X - left.Center.X, right.Center.Y - left.Center.Y);
        _turns = right.QuarterTurns - left.QuarterTurns;
        _adjusted = true;
    }

    private bool SameShape
        => Math.Abs(left.ShownWidth * right.ShownHeight / (left.ShownHeight * right.ShownWidth) - 1) <= ShapeTolerance;
}
