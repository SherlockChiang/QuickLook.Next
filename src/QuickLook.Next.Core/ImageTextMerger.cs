using System.Text;

namespace QuickLook.Next.Core;

/// <summary>
/// Joins what two recognizers read in the same picture. One for Chinese or Japanese reads those
/// characters, but breaks numbers and addresses; one for an alphabet reads these well and turns the
/// characters into nonsense. Each keeps what it is good at.
/// </summary>
public static class ImageTextMerger
{
    /// <param name="ideographic">Lines of the Chinese or Japanese recognizer, if there is one.</param>
    /// <param name="alphabetic">Lines of the other recognizer, if there is one.</param>
    public static IReadOnlyList<ImageTextLine> Merge(
        IReadOnlyList<ImageTextLine> ideographic, IReadOnlyList<ImageTextLine> alphabetic)
    {
        if (ideographic.Count == 0)
            return alphabetic.Select(line => Space(line.Angle, line.Words, allSpaced: true)).ToList();

        var lines = ideographic.Select(line => (line.Angle, Words: line.Words.ToList(), Read: new HashSet<ImageTextWord>())).ToList();
        var extra = new List<ImageTextLine>();
        foreach (ImageTextLine line in alphabetic)
        {
            var alone = new List<ImageTextWord>();
            foreach (ImageTextWord word in line.Words)
            {
                int home = -1;
                bool wanted = true;
                for (int i = 0; i < lines.Count && wanted; i++)
                {
                    List<ImageTextWord> words = lines[i].Words;
                    int first = words.FindIndex(other => Covers(word, line.Angle, other));
                    if (first < 0)
                        continue;
                    int last = words.FindLastIndex(other => Covers(word, line.Angle, other));
                    wanted = IsBetter(word, words, first, last);
                    if (!wanted)
                        break;
                    words.RemoveAll(other => Covers(word, line.Angle, other));
                    if (home < 0)
                    {
                        home = i;
                        words.Insert(Math.Min(first, words.Count), word);
                        lines[i].Read.Add(word);
                    }
                }
                if (!wanted || home >= 0)
                    continue;
                // The other recognizer missed this word, but may have read the ones around it.
                home = lines.FindIndex(other => IsBeside(word, other.Angle, other.Words));
                if (home >= 0)
                {
                    Insert(lines[home].Words, word, lines[home].Angle);
                    lines[home].Read.Add(word);
                }
                else if (word.Text.Any(char.IsLetterOrDigit))
                    alone.Add(word);
            }
            if (alone.Count > 0)
                extra.Add(Space(line.Angle, alone, allSpaced: true));
        }

        var merged = lines.Where(line => line.Words.Count > 0)
            .Select(line => Space(line.Angle, line.Words, allSpaced: false, line.Read)).ToList();
        foreach (ImageTextLine line in extra)
        {
            int below = merged.FindIndex(other => other.Words[0].Y > line.Words[0].Y);
            merged.Insert(below < 0 ? merged.Count : below, line);
        }
        return merged;
    }

    /// <summary>The words from one to another as text; each line of the picture stays a line.</summary>
    public static string Join(IEnumerable<ImageTextLine> lines)
    {
        var text = new StringBuilder();
        foreach (ImageTextLine line in lines)
        {
            if (text.Length > 0)
                text.Append("\r\n");
            for (int i = 0; i < line.Words.Count; i++)
                text.Append(i > 0 && line.Words[i].Space ? " " : "").Append(line.Words[i].Text);
        }
        return text.ToString();
    }

    private static bool IsBetter(ImageTextWord word, List<ImageTextWord> words, int first, int last)
    {
        int ideographs = 0, all = 0;
        for (int i = first; i <= last; i++)
        {
            all += words[i].Text.Length;
            ideographs += words[i].Text.Count(IsIdeograph);
        }
        // A dash or a digit is often taken for a character.
        if (ideographs * 4 <= all)
            return true;
        // So is a short word at times, but then it stands alone among words.
        return ideographs == 1 && word.Text.All(char.IsAscii) && word.Text.Count(char.IsAsciiLetter) >= 2
            && !(first > 0 && words[first - 1].Text.Any(IsIdeograph))
            && !(last + 1 < words.Count && words[last + 1].Text.Any(IsIdeograph));
    }

    private static bool Covers(ImageTextWord word, double angle, ImageTextWord other)
    {
        (double along, double across) = Offset(word, angle, other);
        return Math.Abs(along) <= word.Width / 2 && Math.Abs(across) <= Math.Max(word.Height, other.Height) / 2;
    }

    private static bool IsBeside(ImageTextWord word, double angle, List<ImageTextWord> words)
        => words.Exists(other =>
        {
            (double along, double across) = Offset(word, angle, other);
            double height = Math.Max(word.Height, other.Height);
            return Math.Abs(across) <= height / 2 && Math.Abs(along) - (word.Width + other.Width) / 2 <= height * 1.5;
        });

    private static void Insert(List<ImageTextWord> words, ImageTextWord word, double angle)
    {
        int next = words.FindIndex(other => Offset(word, angle, other).Along > 0);
        words.Insert(next < 0 ? words.Count : next, word);
    }

    /// <summary>From one center to another, along the line and across it.</summary>
    private static (double Along, double Across) Offset(ImageTextWord from, double angle, ImageTextWord to)
    {
        (double sin, double cos) = Math.SinCos(angle * Math.PI / 180);
        (double x, double y) = (to.X - from.X, to.Y - from.Y);
        return (x * cos + y * sin, y * cos - x * sin);
    }

    private static ImageTextLine Space(
        double angle, IReadOnlyList<ImageTextWord> words, bool allSpaced, HashSet<ImageTextWord>? read = null)
    {
        var spaced = new List<ImageTextWord>(words.Count);
        for (int i = 0; i < words.Count; i++)
        {
            ImageTextWord word = words[i];
            if (i == 0)
            {
                spaced.Add(word with { Space = false });
                continue;
            }
            ImageTextWord before = words[i - 1];
            double height = Math.Max(before.Height, word.Height);
            double gap = Offset(before, angle, word).Along - (before.Width + word.Width) / 2;
            // A character and its punctuation bring their own room. Between them only a gap as wide as
            // one of them counts, as between columns.
            char last = before.Text[^1], next = word.Text[0];
            bool inside = IsMarkInside(words, i);
            bool own = inside || IsMarkInside(words, i - 1) || (IsWide(last) && IsWide(next))
                || IsWideMark(last) || IsWideMark(next);
            bool space = allSpaced || (read?.Contains(before) == true && read.Contains(word))
                || gap > height * (own ? 1.0 : 0.25);
            spaced.Add(word with { Text = inside ? Narrow(next).ToString() : word.Text, Space = space });
        }
        return new ImageTextLine(angle, spaced);
    }

    private static bool IsMarkInside(IReadOnlyList<ImageTextWord> words, int at)
        => at > 0 && at + 1 < words.Count
            && words[at].Text.Length == 1 && Narrow(words[at].Text[0]) != words[at].Text[0]
            && char.IsAsciiLetterOrDigit(words[at - 1].Text[^1]) && char.IsAsciiLetterOrDigit(words[at + 1].Text[0]);

    // What the marks inside a number, a date or an address are read as without the other recognizer.
    private static char Narrow(char mark) => mark switch
    {
        '一' or '－' or '—' => '-',
        '，' => ',',
        '．' or '·' or '。' => '.',
        '：' => ':',
        '／' => '/',
        '×' => 'x',
        _ => mark,
    };

    private static bool IsIdeograph(char c)
        => c is (>= '\u3040' and <= '\u30FF') or (>= '\u3400' and <= '\u9FFF') or (>= '\uF900' and <= '\uFAFF')
            && c != '一';

    /// <summary>Characters written without spaces, with their punctuation.</summary>
    private static bool IsWide(char c)
        => IsIdeograph(c) || c == '一' || IsWideMark(c);

    private static bool IsWideMark(char c)
        => c is (>= '\u3000' and <= '\u303F') or (>= '\uFF00' and <= '\uFFEF');
}
