using System.Runtime.InteropServices.WindowsRuntime;
using QuickLook.Next.Core;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.System.UserProfile;

namespace QuickLook.Next.RasterHost;

/// <summary>
/// Reads text with the recognizers that come with Windows. They work on this computer only, and which
/// languages there are depends on the languages installed in Windows.
/// </summary>
internal static class ImageTextRecognizer
{
    // Text lower than this many pixels is worth a second look at twice the size.
    private const double SmallText = 26;
    private const long MaxEnlargedPixels = 25_000_000;

    /// <returns>Null when Windows has no language to recognize text in.</returns>
    public static async Task<ImageText?> RecognizeAsync(
        RetainedRasterSourceLease source, ImageRegion region, int quarterTurns, CancellationToken token)
    {
        if (CreateEngines() is (null, null))
            return null;

        bool small = false;
        bool canEnlarge = (long)region.Width * region.Height <= MaxEnlargedPixels;
        List<ImageTextLine> lines = await ReadPiecesAsync(
            region, ImageTextBudget.Split(region), quarterTurns, parallel: 1, async piece =>
            {
                List<ImageTextLine> read = small ? [] : await ReadAsync(source, piece, quarterTurns, token);
                small |= canEnlarge && IsSmall(read) && ImageTextPixels.Enlarge(piece.Width, piece.Height) < 1.5;
                return small
                    ? await ReadPiecesAsync(
                        piece, ImageTextBudget.Split(piece, ImageRegion.MaxPixels / 4, overlap: 64), quarterTurns, parallel: 3,
                        part => ReadAsync(source, part, quarterTurns, token))
                    : read;
            });

        (int width, int height) = Shown(region, quarterTurns);
        int remaining = ImageText.MaxWords;
        bool truncated = lines.Count > ImageText.MaxLines;
        var bounded = new List<ImageTextLine>(Math.Min(lines.Count, ImageText.MaxLines));
        foreach (ImageTextLine line in lines.Take(ImageText.MaxLines))
        {
            if (remaining == 0)
            {
                truncated = true;
                break;
            }
            truncated |= line.Words.Count > remaining;
            var words = new List<ImageTextWord>(Math.Min(line.Words.Count, remaining));
            foreach (ImageTextWord word in line.Words.Take(remaining))
            {
                truncated |= word.Text.Length > ImageText.MaxWordLength;
                words.Add(Bound(word, width, height));
            }
            remaining -= words.Count;
            bounded.Add(line with { Words = words });
        }
        return new ImageText(width, height, bounded) { Truncated = truncated };
    }

    /// <summary>Reads each piece and moves what it owns to its place in the whole region.</summary>
    private static async Task<List<ImageTextLine>> ReadPiecesAsync(
        ImageRegion region, IEnumerable<(ImageRegion Piece, int From, int To)> pieces, int quarterTurns, int parallel,
        Func<ImageRegion, Task<List<ImageTextLine>>> read)
    {
        (ImageRegion Piece, int From, int To)[] all = pieces.ToArray();
        var found = new List<ImageTextLine>[all.Length];
        await Parallel.ForAsync(0, all.Length, new ParallelOptions { MaxDegreeOfParallelism = parallel }, async (i, _) =>
            found[i] = await read(all[i].Piece));

        bool tall = region.Height >= region.Width;
        // Turned around, the text begins in the last piece.
        if (quarterTurns == 2 || quarterTurns == (tall ? 1 : 3))
        {
            Array.Reverse(all);
            Array.Reverse(found);
        }
        (int width, int height) = Shown(region, quarterTurns);
        var lines = new List<ImageTextLine>();
        for (int i = 0; i < all.Length; i++)
        {
            (ImageRegion piece, int from, int to) = all[i];
            (int left, int top) = (piece.X - region.X, piece.Y - region.Y);
            (int right, int bottom) = (region.Width - left - piece.Width, region.Height - top - piece.Height);
            (int x, int y) = quarterTurns switch
            {
                1 => (bottom, left),
                2 => (right, bottom),
                3 => (top, right),
                _ => (left, top),
            };
            foreach (ImageTextLine line in found[i])
            {
                List<ImageTextWord> owned = line.Words
                    .Select(word => word with { X = word.X + x, Y = word.Y + y })
                    .Where(word => all.Length == 1 || (Position(word) >= from && Position(word) < to))
                    .ToList();
                if (owned.Count > 0)
                    lines.Add(line with { Words = owned });
            }
        }
        return lines;

        // Along the side that was split, before the turn.
        double Position(ImageTextWord word) => tall
            ? quarterTurns switch { 1 => width - word.X, 2 => height - word.Y, 3 => word.X, _ => word.Y }
            : quarterTurns switch { 1 => word.Y, 2 => width - word.X, 3 => height - word.Y, _ => word.X };
    }

    /// <summary>Decodes and reads one piece. Positions are pixels of the piece as it is shown.</summary>
    private static async Task<List<ImageTextLine>> ReadAsync(
        RetainedRasterSourceLease source, ImageRegion piece, int quarterTurns, CancellationToken token)
    {
        NativeDecodedImage image = await ImageDecodePipeline.DecodeFullSizeAsync(source, piece, token)
            ?? throw new InvalidDataException("no pixels to recognize");
        token.ThrowIfCancellationRequested();
        (byte[] gray, int grayWidth, int grayHeight) =
            ImageTextPixels.Prepare(image.Bgra, image.Width, image.Height, quarterTurns);
        using SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
            gray.AsBuffer(), BitmapPixelFormat.Gray8, grayWidth, grayHeight);
        (OcrEngine? ideographic, OcrEngine? alphabetic) = CreateEngines();
        Task<IReadOnlyList<ImageTextLine>> first = ReadAsync(ideographic, bitmap, token);
        Task<IReadOnlyList<ImageTextLine>> second = ReadAsync(alphabetic, bitmap, token);
        // The bitmap has to live until both are done with it.
        await Task.WhenAll(first, second);

        (int width, int height) = Shown(piece, quarterTurns);
        (double scaleX, double scaleY) = ((double)width / grayWidth, (double)height / grayHeight);
        return ImageTextMerger.Merge(first.Result, second.Result).Select(line => line with
        {
            Words = line.Words.Select(word => word with
            {
                X = word.X * scaleX,
                Y = word.Y * scaleY,
                Width = word.Width * scaleX,
                Height = word.Height * scaleY,
            }).ToList(),
        }).ToList();
    }

    private static (int Width, int Height) Shown(ImageRegion region, int quarterTurns)
        => (quarterTurns & 1) == 0 ? (region.Width, region.Height) : (region.Height, region.Width);

    private static bool IsSmall(List<ImageTextLine> lines)
    {
        List<double> heights = lines.SelectMany(line => line.Words).Select(word => word.Height).Order().ToList();
        return heights.Count > 0 && heights[heights.Count / 2] < SmallText;
    }

    private static ImageTextWord Bound(ImageTextWord word, int width, int height) => word with
    {
        Text = word.Text.Length <= ImageText.MaxWordLength ? word.Text
            : word.Text[..(char.IsHighSurrogate(word.Text[ImageText.MaxWordLength - 1])
                ? ImageText.MaxWordLength - 1 : ImageText.MaxWordLength)],
        X = Math.Round(Math.Clamp(word.X, 0, width), 1),
        Y = Math.Round(Math.Clamp(word.Y, 0, height), 1),
        Width = Math.Max(0.1, Math.Round(word.Width, 1)),
        Height = Math.Max(0.1, Math.Round(word.Height, 1)),
    };

    /// <summary>The user's first language of each kind. A Chinese or Japanese recognizer is used even if it is not preferred.</summary>
    internal static (OcrEngine? Ideographic, OcrEngine? Alphabetic) CreateEngines()
    {
        OcrEngine? ideographic = null, alphabetic = null;
        IEnumerable<string> tags = GlobalizationPreferences.Languages
            .Concat(OcrEngine.AvailableRecognizerLanguages.Select(language => language.LanguageTag)
                .OrderByDescending(tag => tag.StartsWith("en", StringComparison.OrdinalIgnoreCase)));
        foreach (string tag in tags)
        {
            if (ideographic is not null && alphabetic is not null)
                break;
            if (!Language.IsWellFormed(tag) || OcrEngine.TryCreateFromLanguage(new Language(tag)) is not { } engine)
                continue;
            string language = engine.RecognizerLanguage.LanguageTag;
            if (language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                || language.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
                ideographic ??= engine;
            else
                alphabetic ??= engine;
        }
        return (ideographic, alphabetic);
    }

    private static async Task<IReadOnlyList<ImageTextLine>> ReadAsync(
        OcrEngine? engine, SoftwareBitmap bitmap, CancellationToken token)
    {
        if (engine is null)
            return [];
        OcrResult result = await engine.RecognizeAsync(bitmap).AsTask(token);
        double angle = result.TextAngle is { } degrees && double.IsFinite(degrees) ? degrees : 0;
        (double sin, double cos) = Math.SinCos(angle * Math.PI / 180);
        (double middleX, double middleY) = (bitmap.PixelWidth / 2.0, bitmap.PixelHeight / 2.0);
        var lines = new List<ImageTextLine>(result.Lines.Count);
        foreach (OcrLine line in result.Lines)
        {
            // Windows gives the boxes as if the text had been turned level around the middle first.
            List<ImageTextWord> words = line.Words.Where(word => word.Text.Length > 0).Select(word =>
            {
                Windows.Foundation.Rect box = word.BoundingRect;
                double x = box.X + box.Width / 2 - middleX;
                double y = box.Y + box.Height / 2 - middleY;
                return new ImageTextWord(
                    word.Text, middleX + x * cos - y * sin, middleY + x * sin + y * cos, box.Width, box.Height);
            }).ToList();
            if (words.Count > 0)
                lines.Add(new ImageTextLine(angle, words));
        }
        return lines;
    }
}
