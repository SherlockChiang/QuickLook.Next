namespace QuickLook.Next.App;

// ItemClick can follow pointer release. Keep the drag decision until that
// click is consumed, but never let another pointer move or finish the drag.
internal sealed class FilmstripDrag
{
    private uint? _pointer;
    private double _startX;
    private double _offset;
    private bool _suppressClick;

    public bool Begin(uint pointer, double x, double offset)
    {
        if (_pointer.HasValue)
            return false;
        _pointer = pointer;
        _startX = x;
        _offset = offset;
        _suppressClick = false;
        return true;
    }

    public double? Move(uint pointer, double x)
    {
        if (_pointer != pointer)
            return null;
        double delta = x - _startX;
        _suppressClick |= Math.Abs(delta) > 5;
        return _offset - delta;
    }

    public bool End(uint pointer)
    {
        if (_pointer != pointer)
            return false;
        _pointer = null;
        return true;
    }

    public bool ConsumeClick()
    {
        bool suppressed = _suppressClick;
        _suppressClick = false;
        return suppressed;
    }
}
