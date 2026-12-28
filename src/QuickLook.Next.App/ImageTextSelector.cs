using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>Selecting recognized words in reading order. Positions are those of the <see cref="ImageText"/>.</summary>
internal sealed class ImageTextSelector
{
    private readonly ImageText _text;
    private readonly (int Line, int Word)[] _words;
    private (double X, double Y) _pressed;
    private int _anchor = -1;
    private int _end = -1;

    public ImageTextSelector(ImageText text)
    {
        _text = text;
        _words = text.Lines.SelectMany((line, i) => line.Words.Select((_, j) => (i, j))).ToArray();
    }

    public bool HasSelection => _anchor >= 0 && _end >= 0;

    /// <summary>The selected text, or all of it when nothing is selected.</summary>
    public string Text => ImageTextMerger.Join(Lines(HasSelection));

    /// <summary>Presses on a word select it. Beside the text the selection goes, but a drag can start there.</summary>
    public void Press(double x, double y, bool extend)
    {
        if (extend && HasSelection)
        {
            _end = Nearest(x, y).Word;
            return;
        }
        _pressed = (x, y);
        (int word, bool inside) = Nearest(x, y);
        _anchor = _end = inside ? word : -1;
    }

    public void Drag(double x, double y)
    {
        if (_anchor < 0)
            _anchor = Nearest(_pressed.X, _pressed.Y).Word;
        _end = Nearest(x, y).Word;
    }

    public bool IsOver(double x, double y) => Nearest(x, y).Inside;

    /// <summary>Whether there is text in a rectangle.</summary>
    public bool Touches(double left, double top, double right, double bottom)
        => _text.Lines.Any(line => line.Words.Any(word =>
            word.X + word.Width / 2 > left && word.X - word.Width / 2 < right
            && word.Y + word.Height / 2 > top && word.Y - word.Height / 2 < bottom));

    public void SelectLine(double x, double y)
    {
        (int word, bool inside) = Nearest(x, y);
        if (!inside)
            return;
        int line = _words[word].Line;
        _anchor = Array.FindIndex(_words, entry => entry.Line == line);
        _end = Array.FindLastIndex(_words, entry => entry.Line == line);
    }

    public void SelectAll() => (_anchor, _end) = (0, _words.Length - 1);

    /// <summary>The corners of a box around each line, or around the selected part of it.</summary>
    public IEnumerable<(double X, double Y)[]> Boxes(bool selected)
        => selected && !HasSelection ? [] : Lines(selected).Select(Box);

    private IEnumerable<ImageTextLine> Lines(bool selected)
    {
        if (!selected)
            return _text.Lines;
        (int first, int last) = (Math.Min(_anchor, _end), Math.Max(_anchor, _end));
        return _words[first..(last + 1)].GroupBy(entry => entry.Line).Select(group =>
        {
            ImageTextLine line = _text.Lines[group.Key];
            return line with { Words = group.Select(entry => line.Words[entry.Word]).ToList() };
        });
    }

    private static (double X, double Y)[] Box(ImageTextLine line)
    {
        (double sin, double cos) = Math.SinCos(line.Angle * Math.PI / 180);
        double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
        foreach (ImageTextWord word in line.Words)
        {
            (double along, double across) = (word.X * cos + word.Y * sin, word.Y * cos - word.X * sin);
            left = Math.Min(left, along - word.Width / 2);
            right = Math.Max(right, along + word.Width / 2);
            top = Math.Min(top, across - word.Height / 2);
            bottom = Math.Max(bottom, across + word.Height / 2);
        }
        // The boxes of Windows end where the ink does.
        double room = (bottom - top) * 0.1;
        (left, top, right, bottom) = (left - room, top - room, right + room, bottom + room);
        return [Corner(left, top), Corner(right, top), Corner(right, bottom), Corner(left, bottom)];

        (double X, double Y) Corner(double along, double across)
            => (along * cos - across * sin, along * sin + across * cos);
    }

    private (int Word, bool Inside) Nearest(double x, double y)
    {
        (int nearest, double least) = (0, double.MaxValue);
        int at = 0;
        foreach (ImageTextLine line in _text.Lines)
        {
            (double sin, double cos) = Math.SinCos(line.Angle * Math.PI / 180);
            foreach (ImageTextWord word in line.Words)
            {
                (double dx, double dy) = (x - word.X, y - word.Y);
                double beside = Math.Max(0, Math.Abs(dx * cos + dy * sin) - word.Width / 2 - word.Height * 0.2);
                double above = Math.Max(0, Math.Abs(dy * cos - dx * sin) - word.Height / 2 - word.Height * 0.1);
                // Whoever drags beyond the end of a line still means that line.
                double distance = beside + above * 10;
                if (distance < least)
                    (nearest, least) = (at, distance);
                at++;
            }
        }
        return (nearest, least == 0);
    }
}
