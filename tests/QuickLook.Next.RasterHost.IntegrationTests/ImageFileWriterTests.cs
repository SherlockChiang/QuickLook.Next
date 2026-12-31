using QuickLook.Next.App;
using QuickLook.Next.Contracts;
using Windows.Graphics.Imaging;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

/// <summary>Files are written with the encoders of Windows and read back with its decoders.</summary>
public sealed class ImageFileWriterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ql-save-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // Three columns by two rows; the blue channel numbers the pixels 1 to 6.
    private static byte[] Pixels()
        => [.. Enumerable.Range(1, 6).SelectMany(n => new byte[] { (byte)n, (byte)(n * 10), (byte)(n * 20), 255 })];

    [Theory]
    [InlineData(0, 3, "123456")]
    [InlineData(1, 2, "415263")]
    [InlineData(2, 3, "654321")]
    [InlineData(3, 2, "362514")]
    [InlineData(-1, 2, "362514")]
    public async Task A_file_is_turned_the_way_the_picture_is_shown(int turns, int columns, string expected)
    {
        var (bgra, width, height) = await ReadAsync(await SaveAsync("a.png", Pixels(), 3, 2, turns));
        Assert.Equal((columns, 6 / columns), (width, height));
        Assert.Equal(expected, string.Concat(bgra.Where((_, i) => i % 4 == 0)));
        // Exactly the other colors as well.
        Assert.Equal(Pixels().Order(), bgra.Order());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Every_pixel_of_a_larger_picture_finds_its_place(int turns)
    {
        // Neither side is a multiple of the squares that are turned at once.
        const int Width = 211, Height = 130;
        var pixels = new byte[Width * Height * 4];
        for (int i = 0; i < Width * Height; i++)
            (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = ((byte)i, (byte)(i >> 8), 7, 255);
        var (bgra, width, height) = await ReadAsync(await SaveAsync("a.png", pixels, Width, Height, turns));
        Assert.Equal(turns == 2 ? (Width, Height) : (Height, Width), (width, height));
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int source = turns switch
                {
                    1 => (Height - 1 - x) * Width + y,
                    2 => (Height - 1 - y) * Width + Width - 1 - x,
                    _ => x * Width + Width - 1 - y,
                };
                Assert.Equal(pixels[(source * 4)..(source * 4 + 4)], bgra[((y * width + x) * 4)..((y * width + x) * 4 + 4)]);
            }
    }

    [Fact]
    public async Task Transparent_parts_stay_in_a_PNG_and_are_white_in_a_JPEG()
    {
        // Half-transparent red and empty columns, premultiplied, wide enough for the blocks of a JPEG.
        const int Edge = 32;
        var pixels = new byte[Edge * Edge * 4];
        for (int i = 0; i < pixels.Length; i += 4)
            if (i / 4 % Edge < Edge / 2)
                (pixels[i + 2], pixels[i + 3]) = (128, 128);

        var (png, _, _) = await ReadAsync(await SaveAsync("a.png", pixels, Edge, Edge));
        Assert.Equal([0, 0, 255, 128], png[..4]);
        Assert.Equal(0, png[^1]);

        var (jpeg, _, _) = await ReadAsync(await SaveAsync("a.jpg", pixels, Edge, Edge));
        Assert.InRange(jpeg[0], 119, 135);
        Assert.InRange(jpeg[2], 247, 255);
        Assert.All(jpeg[^4..], channel => Assert.InRange(channel, 247, 255));
    }

    [Fact]
    public async Task A_photo_keeps_when_it_was_taken_and_with_what_but_not_where()
    {
        string path = await SaveAsync("a.jpg", new byte[64 * 64 * 4], 64, 64, metadata: new ImageMetadata
        {
            Make = "Maker",
            Model = "Camera 1",
            LensModel = "Lens 50",
            FNumber = 2.8,
            ExposureTime = 0.004,
            FocalLength = 50,
            Iso = 200,
            DateTime = "2024:05:06 07:08:09",
            Orientation = 6,
            Latitude = 22.3,
            Longitude = 114.2,
        });
        using var file = new MemoryStream(await File.ReadAllBytesAsync(path));
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(file.AsRandomAccessStream());
        string[] names =
        [
            "/app1/ifd/exif/{ushort=36867}", "System.Photo.CameraManufacturer", "System.Photo.CameraModel",
            "System.Photo.ExposureTime", "System.Photo.FNumber", "System.Photo.FocalLength", "System.Photo.ISOSpeed",
            "System.Photo.LensModel",
        ];
        var facts = await decoder.BitmapProperties.GetPropertiesAsync(names);
        Assert.Equal(names, facts.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(
            ["2024:05:06 07:08:09", "Maker", "Camera 1", 0.004, 2.8, 50.0, (ushort)200, "Lens 50"], names.Select(name => facts[name].Value));
        var other = await decoder.BitmapProperties.GetPropertiesAsync(["System.Photo.Orientation", "/app1/ifd/gps"]);
        Assert.Empty(other);
    }

    [Theory]
    [InlineData("2024:05:06 07:08:09", "2024:05:06 07:08:09")]
    [InlineData("2024-05-06 07:08:09\0", "2024:05:06 07:08:09")]
    [InlineData("2024-05-06T07:08:09.0000000", "2024:05:06 07:08:09")]
    [InlineData("0000:00:00 00:00:00", null)]
    [InlineData("yesterday", null)]
    [InlineData(null, null)]
    public void Only_a_real_time_is_written(string? text, string? expected) => Assert.Equal(expected, ImageFileWriter.ExifTime(text));

    [Theory]
    [InlineData(0.004, 1u, 250u)]
    [InlineData(0.000125, 1u, 8000u)]
    [InlineData(0.4, 400u, 1000u)]
    [InlineData(1.0, 1u, 1u)]
    [InlineData(2.8, 2800u, 1000u)]
    public void Values_are_written_as_fractions(double value, uint numerator, uint denominator)
        => Assert.Equal(numerator | (ulong)denominator << 32, ImageFileWriter.Rational(value));

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(1e30)]
    [InlineData(1e-30)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Values_that_mean_nothing_are_left_out(double? value) => Assert.Null(ImageFileWriter.Rational(value));

    [Fact]
    public void A_universal_time_goes_back_to_the_clock_of_the_camera()
    {
        var taken = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Local);
        Assert.Equal("2024:05:06 07:08:09", ImageFileWriter.ExifTime(taken.ToUniversalTime().ToString("O")));
    }

    [Fact]
    public async Task A_file_in_use_stays_as_it_was()
    {
        string path = Path.Combine(_folder, "shown.png");
        await File.WriteAllTextAsync(path, "original");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<SystemException>(() => SaveAsync("shown.png", Pixels(), 3, 2));
        Assert.Equal("original", await File.ReadAllTextAsync(path));
        Assert.Equal([path], Directory.GetFiles(_folder));

        await SaveAsync("shown.png", Pixels(), 3, 2);
        Assert.Equal(3, (await ReadAsync(path)).Width);
        Assert.Equal([path], Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task A_name_nobody_agreed_to_replace_is_not_replaced()
    {
        string path = Path.Combine(_folder, "a.png");
        await File.WriteAllTextAsync(path, "original");
        await Assert.ThrowsAnyAsync<IOException>(() => SaveAsync("a.png", Pixels(), 3, 2, replace: false));
        Assert.Equal("original", await File.ReadAllTextAsync(path));
        Assert.Equal([path], Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task A_canceled_save_leaves_nothing_behind()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SaveAsync("a.png", Pixels(), 3, 2, token: canceled.Token));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    private async Task<string> SaveAsync(
        string name, byte[] bgra, int width, int height, int turns = 0, bool replace = true, ImageMetadata? metadata = null,
        CancellationToken token = default)
    {
        string path = Path.Combine(_folder, name);
        ImageFileFormat format = ImageSavePolicy.FormatOf(path)!.Value;
        using SoftwareBitmap bitmap = ImageFileWriter.Take(bgra, width, height, turns, format);
        await ImageFileWriter.WriteAsync(path, replace, bitmap, format, metadata, token);
        return path;
    }

    private static async Task<(byte[] Bgra, int Width, int Height)> ReadAsync(string path)
    {
        using var file = new MemoryStream(await File.ReadAllBytesAsync(path));
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(file.AsRandomAccessStream());
        PixelDataProvider pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return (pixels.DetachPixelData(), (int)decoder.PixelWidth, (int)decoder.PixelHeight);
    }
}
