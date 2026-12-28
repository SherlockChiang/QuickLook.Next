using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// The text of a PDF page and where it is. All places are in hundredths of a point from the top left
/// corner of the page.
/// </summary>
internal sealed class PdfPageLines
{
    // How far beside its text a pointer still means it, compared with the height of a line.
    private const double Reach = 0.25;
    // Lines of a paragraph are not further apart than this, compared with their height.
    private const double MaxLineGap = 1;

    private readonly Line[] _lines;
    private readonly List<Block> _blocks = [];

    public PdfPageLines(PdfPageText page)
    {
        Page = page;
        _lines = new Line[page.Lines.Length];
        for (int index = 0; index < _lines.Length; index++)
        {
            var line = new Line(page.Lines[index]);
            _lines[index] = line;
            if (_blocks.Count > 0 && Continues(_blocks[^1], line))
                _blocks[^1].Add(line);
            else
                _blocks.Add(new Block(index, line));
        }
    }

    public PdfPageText Page { get; }
    public string Text => Page.Text;

    /// <summary>Whether a point is on text, or between the lines of a paragraph.</summary>
    public bool IsOver(double x, double y) => _blocks.Exists(block => block.IsOver(x, y));

    /// <summary>
    /// The place between two characters that a point means. Above and below a paragraph these are its
    /// ends, and beside it the ends of its lines.
    /// </summary>
    public int OffsetAt(double x, double y)
    {
        if (Find(x, y) is not { } found)
            return 0;
        (Block block, int index) = found;
        if (index < 0)
            return _lines[block.First].Start;
        if (index == block.Count)
            return _lines[block.First + index - 1].End;
        Line line = _lines[block.First + index];
        return Snap(line.OffsetAt(line.Along(x, y)));
    }

    /// <summary>The character at a point, or -1 beside the text.</summary>
    public int CharacterAt(double x, double y)
    {
        if (!IsOver(x, y) || Find(x, y) is not { } found)
            return -1;
        (Block block, int index) = found;
        Line line = _lines[block.First + Math.Clamp(index, 0, block.Count - 1)];
        int character = line.CharacterAt(line.Along(x, y));
        return character > line.Start && char.IsLowSurrogate(Text[character]) ? character - 1 : character;
    }

    /// <summary>The line that a character is in.</summary>
    public (int Start, int End) LineAt(int character)
    {
        Line line = _lines[IndexOfLine(character)];
        return (line.Start, line.End);
    }

    /// <summary>The corners of a box around each piece of a line between two places.</summary>
    public IEnumerable<(double X, double Y)[]> Boxes(int start, int end)
    {
        if (_lines.Length == 0 || start >= end)
            yield break;
        for (int index = IndexOfLine(start); index < _lines.Length && _lines[index].Start < end; index++)
        {
            Line line = _lines[index];
            double from = line.PlaceOf(Math.Max(start, line.Start));
            double to = line.PlaceOf(Math.Min(end, line.End));
            if (to > from)
                yield return [line.Corner(from, 0), line.Corner(to, 0), line.Corner(to, line.Height), line.Corner(from, line.Height)];
        }
    }

    private int IndexOfLine(int character)
    {
        int first = 0, last = _lines.Length - 1;
        while (first < last)
        {
            int middle = (first + last + 1) / 2;
            if (_lines[middle].Start <= character)
                first = middle;
            else
                last = middle - 1;
        }
        return first;
    }

    // Two code units of one character stay together.
    private int Snap(int offset)
        => offset > 0 && offset < Text.Length && char.IsLowSurrogate(Text[offset]) && char.IsHighSurrogate(Text[offset - 1])
            ? offset + 1
            : offset;

    /// <summary>The block a point means and the line in it: -1 above its lines, and their number below.</summary>
    private (Block Block, int Line)? Find(double x, double y)
    {
        Block? nearest = null;
        double least = double.MaxValue;
        foreach (Block block in _blocks)
        {
            double distance = block.DistanceTo(x, y);
            // Of texts that overlap, the smaller one is harder to hit.
            if (distance < least || (distance == least && block.Area < nearest!.Area))
                (nearest, least) = (block, distance);
        }
        if (nearest is null)
            return null;

        double beside = nearest.Frame.Beside(x, y);
        Line first = _lines[nearest.First], last = _lines[nearest.First + nearest.Count - 1];
        if (beside < nearest.Top - first.Height * Reach)
            return (nearest, -1);
        if (beside > nearest.Bottom + last.Height * Reach)
            return (nearest, nearest.Count);

        int found = 0;
        least = double.MaxValue;
        for (int index = 0; index < nearest.Count; index++)
        {
            Line line = _lines[nearest.First + index];
            double top = nearest.Frame.Beside(line.X, line.Y);
            // Lines may overlap, so the one whose middle is closest is meant.
            double distance = Math.Abs(beside - top - line.Height / 2) / line.Height;
            if (distance < least)
                (found, least) = (index, distance);
        }
        return (nearest, found);
    }

    private static bool Continues(Block block, Line next)
    {
        Line frame = block.Frame;
        if (frame.DX * next.DX + frame.DY * next.DY < 0.999)
            return false;
        double start = frame.Along(next.X, next.Y), top = frame.Beside(next.X, next.Y);
        double height = Math.Max(next.Height, block.LastHeight);
        return start < block.Right && start + next.Width > block.Left
            && top >= block.LastTop && top - block.Bottom <= height * MaxLineGap;
    }

    private sealed class Line
    {
        private readonly int[] _advances;
        private double[]? _positions;

        public Line(PdfTextLine line)
        {
            (Start, X, Y, Height, _advances) = (line.Start, line.X, line.Y, line.Height, line.Advances);
            (DX, DY) = line.Direction is [int dx, int dy]
                ? ((double)dx / PdfDocumentJson.DirectionUnits, (double)dy / PdfDocumentJson.DirectionUnits)
                : (1, 0);
            Width = _advances.Sum(static advance => (double)advance);
        }

        public int Start { get; }
        public int End => Start + _advances.Length;
        public double X { get; }
        public double Y { get; }
        public double DX { get; }
        public double DY { get; }
        public double Width { get; }
        public double Height { get; }

        public double Along(double x, double y) => (x - X) * DX + (y - Y) * DY;
        public double Beside(double x, double y) => (y - Y) * DX - (x - X) * DY;
        public (double X, double Y) Corner(double along, double beside)
            => (X + along * DX - beside * DY, Y + along * DY + beside * DX);

        public double PlaceOf(int offset)
        {
            // Dense searches can ask for every character on the same line.
            if (_positions is null)
            {
                _positions = new double[_advances.Length + 1];
                for (int index = 0; index < _advances.Length; index++)
                    _positions[index + 1] = _positions[index] + _advances[index];
            }
            return _positions[offset - Start];
        }

        public int OffsetAt(double along)
        {
            double place = 0;
            for (int index = 0; index < _advances.Length; index++)
            {
                if (along < place + _advances[index] / 2.0)
                    return Start + index;
                place += _advances[index];
            }
            return End;
        }

        public int CharacterAt(double along)
        {
            double place = 0;
            for (int index = 0; index < _advances.Length - 1; index++)
            {
                place += _advances[index];
                if (along < place)
                    return Start + index;
            }
            return End - 1;
        }
    }

    /// <summary>Lines below each other, such as a paragraph or a column. Its box is turned like its first line.</summary>
    private sealed class Block
    {
        private double _reach;

        public Block(int first, Line line)
        {
            (First, Frame, Right) = (first, line, line.Width);
            Include(line, 0);
        }

        public int First { get; }
        public int Count { get; private set; }
        public Line Frame { get; }
        public double Left { get; private set; }
        public double Right { get; private set; }
        public double Top { get; private set; }
        public double Bottom { get; private set; }
        public double LastTop { get; private set; }
        public double LastHeight { get; private set; }
        public double Area => (Right - Left) * (Bottom - Top);

        public void Add(Line line)
        {
            double start = Frame.Along(line.X, line.Y);
            Left = Math.Min(Left, start);
            Right = Math.Max(Right, start + line.Width);
            Include(line, Frame.Beside(line.X, line.Y));
        }

        public bool IsOver(double x, double y)
        {
            (double along, double beside) = (Frame.Along(x, y), Frame.Beside(x, y));
            return along >= Left - _reach && along <= Right + _reach && beside >= Top - _reach && beside <= Bottom + _reach;
        }

        public double DistanceTo(double x, double y)
        {
            (double along, double beside) = (Frame.Along(x, y), Frame.Beside(x, y));
            double across = Math.Max(0, Math.Max(Left - along, along - Right));
            double down = Math.Max(0, Math.Max(Top - beside, beside - Bottom));
            return Math.Sqrt(across * across + down * down);
        }

        private void Include(Line line, double top)
        {
            Count++;
            (LastTop, LastHeight) = (top, line.Height);
            Bottom = Math.Max(Bottom, top + line.Height);
            _reach = Math.Max(_reach, line.Height * Reach);
        }
    }
}
