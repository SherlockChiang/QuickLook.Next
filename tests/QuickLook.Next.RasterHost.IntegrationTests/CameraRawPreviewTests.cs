using System.Buffers.Binary;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class CameraRawPreviewTests
{
    // RasterHost does this before it accepts any work.
    static CameraRawPreviewTests() => NativeImageDecoder.EnsureCompatible();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Raw_file_looks_like_its_embedded_photo_with_the_same_orientation(int orientation)
    {
        // The RAW file turns a plain JPEG; the reference JPEG carries the same turn itself.
        string plain = await ImageRegionDecodeTests.CreateImageAsync(".jpg", 1200, 800);
        string reference = await ImageRegionDecodeTests.CreateImageAsync(".jpg", 1200, 800, (ushort)orientation);
        string raw = plain + ".nef";
        try
        {
            await File.WriteAllBytesAsync(raw, Wrap(await File.ReadAllBytesAsync(plain), orientation));
            bool sideways = orientation >= 5;
            var region = new ImageRegion(sideways ? 400 : 600, sideways ? 600 : 400, 111, 73, 200, 150);
            foreach ((uint box, ImageRegion? part) in new (uint, ImageRegion?)[] { (0, null), (600, null), (0, region) })
            {
                NativeDecodedImage expected = Assert.IsType<NativeDecodedImage>(await DecodeAsync(reference, box, part));
                NativeDecodedImage actual = Assert.IsType<NativeDecodedImage>(await DecodeAsync(raw, box, part));
                Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
                Assert.Equal((sideways ? 800 : 1200, sideways ? 1200 : 800), (actual.OriginalWidth, actual.OriginalHeight));
                Assert.Equal(expected.Bgra, actual.Bgra);
            }

            NativeDecodedImage byPath = Assert.IsType<NativeDecodedImage>(
                await SystemImageDecoder.TryDecodeAsync(raw, default, 600, 600));
            Assert.Equal(sideways ? (400, 600) : (600, 400), (byPath.Width, byPath.Height));
        }
        finally
        {
            foreach (string path in new[] { plain, reference, raw })
                File.Delete(path);
        }
    }

    [Fact]
    public async Task Raw_file_without_a_preview_fails_without_touching_the_native_decoder()
    {
        string path = Path.Combine(Path.GetTempPath(), $"quicklook-next-raw-{Guid.NewGuid():N}.cr2");
        try
        {
            await File.WriteAllBytesAsync(path, Wrap([1, 2, 3, 4], 1));
            using var source = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path).Handle;
            long length = new FileInfo(path).Length;
            Assert.Null(CameraRawPreview.Locate(source, length, Path.GetFileName(path), default));
            Assert.Null(await DecodeAsync(path, 600, null));
            Assert.True(NativeImageDecoder.RequiresSystemDecoderHandle(source, length, path));
            Assert.Equal(PreviewErrorCodes.ImageDecodeFailed,
                RasterImagePublisher.CreateImagePreviewError("request", ".cr2").Code);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Reported_ranges_must_stay_inside_the_file()
    {
        var preview = new CameraRawPreview(100, 50, 10, 10, 1);
        Assert.True(preview.IsValid(150));
        Assert.False(preview.IsValid(149));
        Assert.False((preview with { Length = long.MaxValue }).IsValid(150));
        Assert.False((preview with { Offset = 0 }).IsValid(150));
        Assert.False((preview with { Offset = -1 }).IsValid(150));
        Assert.False((preview with { Length = 0 }).IsValid(150));
        Assert.False((preview with { Orientation = 9 }).IsValid(150));
        Assert.False((preview with { Width = 0 }).IsValid(150));
    }

    [Fact]
    public void Large_raw_files_may_be_prefetched_because_only_the_preview_is_read()
    {
        Assert.True(ImagePrefetcher.AcceptsSource(@"C:\photos\a.CR3", 100L << 20));
        Assert.False(ImagePrefetcher.AcceptsSource(@"C:\photos\a.CR3", 300L << 20));
        Assert.False(ImagePrefetcher.AcceptsSource(@"C:\photos\a.jpg", 100L << 20));
        Assert.False(ImagePrefetcher.AcceptsSource(@"C:\photos\a.dng", 0));
    }

    private static async Task<NativeDecodedImage?> DecodeAsync(string path, uint box, ImageRegion? region)
    {
        using var source = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path).Handle;
        return await SystemImageDecoder.TryDecodeHandleAsync(
            source, new FileInfo(path).Length, Path.GetFileName(path), default, box, box, enableHdr: true, region);
    }

    /// <summary>A minimal RAW container: one directory that points at the JPEG and names its orientation.</summary>
    internal static byte[] Wrap(byte[] jpeg, int orientation)
    {
        const int start = 4096;
        var file = new byte[start + jpeg.Length + 512];
        "II*\0"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(8), 3);
        WriteEntry(0, 0x0112, 3, (uint)orientation);
        WriteEntry(1, 0x0201, 4, start);
        WriteEntry(2, 0x0202, 4, (uint)jpeg.Length);
        jpeg.CopyTo(file, start);
        return file;

        void WriteEntry(int index, ushort tag, ushort type, uint value)
        {
            Span<byte> entry = file.AsSpan(10 + index * 12, 12);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, tag);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], type);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], value);
        }
    }
}
