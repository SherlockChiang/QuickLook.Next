using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using WinRT;

namespace QuickLook.Next.App;

/// <summary>Writes pixels as a new picture file. Whatever has the name now stays as it is until the new one is complete.</summary>
internal static class ImageFileWriter
{
    private const float JpegQuality = 0.95f;
    private const double Dpi = 96;

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private unsafe interface IMemoryBufferByteAccess
    {
        void GetBuffer(out byte* buffer, out uint capacity);
    }

    /// <summary>
    /// Takes the pixels out of memory that is only lent, and turns them. A JPEG has no transparent parts, so they become white.
    /// </summary>
    /// <param name="bgra">Premultiplied, top row first.</param>
    /// <param name="quarterTurns">Clockwise. The encoder can turn as well, but needs 10 seconds for a large photo.</param>
    public static unsafe SoftwareBitmap Take(
        ReadOnlySpan<byte> bgra, int width, int height, int quarterTurns, ImageFileFormat format)
    {
        if (width <= 0 || height <= 0 || bgra.Length != checked(width * height * 4))
            throw new ArgumentException("Pixels do not match the image size.", nameof(bgra));
        bool transparent = ImageClipboard.HasTransparency(bgra);
        (int columns, int rows) = (quarterTurns & 1) == 0 ? (width, height) : (height, width);
        var bitmap = new SoftwareBitmap(
            BitmapPixelFormat.Bgra8, columns, rows,
            transparent && format == ImageFileFormat.Png ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore);
        try
        {
            using BitmapBuffer buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Write);
            using IMemoryBufferReference memory = buffer.CreateReference();
            memory.As<IMemoryBufferByteAccess>().GetBuffer(out byte* start, out uint capacity);
            BitmapPlaneDescription plane = buffer.GetPlaneDescription(0);
            if (plane.StartIndex + (long)plane.Stride * (rows - 1) + columns * 4 > capacity)
                throw new InvalidOperationException("The bitmap is smaller than its size says.");
            Turn(MemoryMarshal.Cast<byte, uint>(bgra), width, height, quarterTurns, (uint*)(start + plane.StartIndex), plane.Stride / 4);
            if (transparent && format == ImageFileFormat.Jpeg)
                for (int row = 0; row < rows; row++)
                    PutOnWhite(new Span<byte>(start + plane.StartIndex + (long)row * plane.Stride, columns * 4));
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <param name="replace">Whether a file of that name may be replaced.</param>
    /// <param name="metadata">What a photo keeps of its own: when it was taken and with what, but not where.</param>
    public static async Task WriteAsync(
        string path, bool replace, SoftwareBitmap bitmap, ImageFileFormat format, ImageMetadata? metadata, CancellationToken token)
    {
        string draft = Path.Combine(Path.GetDirectoryName(path)!, $"~{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = new FileStream(draft, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                await EncodeAsync(file, bitmap, format, metadata, token);
            token.ThrowIfCancellationRequested();
            await Task.Run(() => File.Move(draft, path, replace), CancellationToken.None);
        }
        catch
        {
            try { File.Delete(draft); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagLog.Write("App", $"unfinished picture left behind: {ex.HResult:X8}");
            }
            throw;
        }
    }

    private static async Task EncodeAsync(
        Stream file, SoftwareBitmap bitmap, ImageFileFormat format, ImageMetadata? metadata, CancellationToken token)
    {
        using var stream = file.AsRandomAccessStream();
        bool jpeg = format == ImageFileFormat.Jpeg;
        var options = new BitmapPropertySet();
        if (jpeg)
            options.Add("ImageQuality", new BitmapTypedValue(JpegQuality, PropertyType.Single));
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(
            jpeg ? BitmapEncoder.JpegEncoderId : BitmapEncoder.PngEncoderId, stream, options).AsTask(token);
        encoder.SetSoftwareBitmap(bitmap);
        if (jpeg && metadata is not null)
            await DescribeAsync(encoder, metadata, token);
        await encoder.FlushAsync().AsTask(token);
    }

    private static async Task DescribeAsync(BitmapEncoder encoder, ImageMetadata photo, CancellationToken token)
    {
        var facts = new BitmapPropertySet();
        Add("System.Photo.CameraManufacturer", photo.Make, PropertyType.String);
        Add("System.Photo.CameraModel", photo.Model, PropertyType.String);
        Add("System.Photo.LensModel", photo.LensModel, PropertyType.String);
        if (photo.Iso is > 0 and <= ushort.MaxValue)
            Add("System.Photo.ISOSpeed", (ushort)photo.Iso, PropertyType.UInt16);
        // By their names Windows takes these without an error and then writes none of the facts.
        Add("/app1/ifd/exif/{ushort=33434}", Rational(photo.ExposureTime), PropertyType.UInt64);
        Add("/app1/ifd/exif/{ushort=33437}", Rational(photo.FNumber), PropertyType.UInt64);
        Add("/app1/ifd/exif/{ushort=37386}", Rational(photo.FocalLength), PropertyType.UInt64);
        Add("/app1/ifd/exif/{ushort=36867}", ExifTime(photo.DateTime), PropertyType.String);
        if (facts.Count == 0)
            return;
        try { await encoder.BitmapProperties.SetPropertiesAsync(facts).AsTask(token); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The picture is what was asked for.
            DiagLog.Write("App", $"photo facts not written: {ex.HResult:X8}");
        }

        void Add(string name, object? value, PropertyType type)
        {
            if (value is not (null or ""))
                facts.Add(name, new BitmapTypedValue(value, type));
        }
    }

    /// <summary>A fraction with the numerator in the lower half; short times keep their usual form, such as 1/250.</summary>
    internal static ulong? Rational(double? value)
    {
        if (value is not (> 0.000001 and < 1_000_000))
            return null;
        double inverse = Math.Round(1 / value.Value);
        (double numerator, double denominator) = Math.Abs(1 / value.Value - inverse) < inverse * 0.005
            ? (1.0, inverse) : (Math.Round(value.Value * 1000), 1000.0);
        return numerator < 1 ? null : (ulong)numerator | (ulong)denominator << 32;
    }

    /// <summary>The time on the clock of the camera. Some readers get it from Windows, which counts in universal time.</summary>
    internal static string? ExifTime(string? text)
        => DateTime.TryParseExact(
            text?.Trim('\0', ' '), ["yyyy:MM:dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss", "O"],
            CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime taken)
            ? (taken.Kind == DateTimeKind.Utc ? taken.ToLocalTime() : taken).ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture)
            : null;

    private static unsafe void Turn(ReadOnlySpan<uint> from, int width, int height, int quarterTurns, uint* to, int stride)
    {
        // Small squares keep both sides in the cache of the processor, whichever way they are read.
        const int square = 64;
        for (int top = 0; top < height; top += square)
            for (int left = 0; left < width; left += square)
                for (int y = top; y < Math.Min(height, top + square); y++)
                {
                    ReadOnlySpan<uint> line = from.Slice(y * width + left, Math.Min(square, width - left));
                    (int start, int step) = (quarterTurns & 3) switch
                    {
                        1 => (left * stride + height - 1 - y, stride),
                        2 => ((height - 1 - y) * stride + width - 1 - left, -1),
                        3 => ((width - 1 - left) * stride + y, -stride),
                        _ => (y * stride + left, 1),
                    };
                    uint* target = to + start;
                    foreach (uint pixel in line)
                    {
                        *target = pixel;
                        target += step;
                    }
                }
    }

    private static void PutOnWhite(Span<byte> line)
    {
        for (int i = 0; i < line.Length; i += 4)
        {
            int rest = 255 - line[i + 3];
            line[i] = (byte)Math.Min(255, line[i] + rest);
            line[i + 1] = (byte)Math.Min(255, line[i + 1] + rest);
            line[i + 2] = (byte)Math.Min(255, line[i + 2] + rest);
            line[i + 3] = 255;
        }
    }
}
