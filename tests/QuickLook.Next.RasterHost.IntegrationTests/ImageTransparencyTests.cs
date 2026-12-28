using QuickLook.Next.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class ImageTransparencyTests
{
    // Sizes that do not divide the image evenly, where scaling has to round.
    private static readonly uint[] Boxes = [0, 777, 333, 64];

    [Theory]
    [InlineData(".png")]
    [InlineData(".bmp")]
    [InlineData(".jpg")]
    public async Task An_opaque_image_stays_opaque_at_every_size(string extension)
    {
        string path = await CreateImageAsync(extension, transparent: false);
        try
        {
            foreach (uint box in Boxes)
                foreach (NativeDecodedImage image in await DecodeAsync(path, extension, box))
                    Assert.False(image.HasTransparency, $"{image.Width}x{image.Height} of box {box}");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task A_transparent_part_is_reported_at_every_size()
    {
        string path = await CreateImageAsync(".png", transparent: true);
        try
        {
            foreach (uint box in Boxes)
                foreach (NativeDecodedImage image in await DecodeAsync(path, ".png", box))
                    Assert.True(image.HasTransparency, $"{image.Width}x{image.Height} of box {box}");
        }
        finally { File.Delete(path); }
    }

    /// <summary>The picture of both decoders. At least one of them reads every format of these tests.</summary>
    private static async Task<IReadOnlyList<NativeDecodedImage>> DecodeAsync(string path, string extension, uint box)
    {
        using var source = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path).Handle;
        long length = new FileInfo(path).Length;
        NativeDecodedImage?[] images =
        [
            await SystemImageDecoder.TryDecodeHandleAsync(source, length, "image" + extension, default, box, box),
            await NativeImageDecoder.TryDecodeHandleAsync(
                source, length, "image" + extension, TimeSpan.FromSeconds(10), default, box, box),
        ];
        NativeDecodedImage[] decoded = [.. images.OfType<NativeDecodedImage>()];
        Assert.NotEmpty(decoded);
        return decoded;
    }

    private static async Task<string> CreateImageAsync(string extension, bool transparent)
    {
        const int Width = 1201, Height = 803;
        var pixels = new byte[Width * Height * 4];
        new Random(7).NextBytes(pixels);
        for (int i = 0; i < Width * Height; i++)
        {
            bool hole = transparent && i % Width > Width - 60 && i / Width > Height - 60;
            pixels[i * 4 + 3] = hole ? (byte)0 : (byte)255;
        }
        using var stream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(
            extension switch
            {
                ".png" => BitmapEncoder.PngEncoderId,
                ".bmp" => BitmapEncoder.BmpEncoderId,
                _ => BitmapEncoder.JpegEncoderId,
            },
            stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8, transparent ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore,
            Width, Height, 96, 96, pixels);
        await encoder.FlushAsync();
        string path = Path.Combine(Path.GetTempPath(), $"quicklook-next-alpha-{Guid.NewGuid():N}{extension}");
        await using var file = File.Create(path);
        stream.Seek(0);
        await stream.AsStreamForRead().CopyToAsync(file);
        return path;
    }
}
