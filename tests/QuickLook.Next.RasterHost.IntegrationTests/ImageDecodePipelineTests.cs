using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class ImageDecodePipelineTests
{
    [Theory]
    [InlineData(true, true, "system")]
    [InlineData(false, true, "native")]
    [InlineData(true, false, "system,native")]
    [InlineData(false, false, "native,system")]
    public async Task OnlyAMissStartsTheOtherDecoder(bool systemFirst, bool firstSucceeds, string expected)
    {
        var calls = new List<string>();
        var result = new NativeDecodedImage(new byte[4], 1, 1, 1, 1);

        Task<NativeDecodedImage?> Decode(string name)
        {
            calls.Add(name);
            return Task.FromResult<NativeDecodedImage?>(firstSucceeds || calls.Count == 2 ? result : null);
        }

        var image = await ImageDecodePipeline.DecodeInOrderAsync(
            systemFirst, () => Decode("system"), () => Decode("native"), CancellationToken.None);
        Assert.Same(result, image);
        Assert.Equal(expected, string.Join(",", calls));
    }

    [Fact]
    public async Task CancellationBeforeFallbackStopsDecoding()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageDecodePipeline.DecodeInOrderAsync(
            true,
            () =>
            {
                cancellation.Cancel();
                return Task.FromResult<NativeDecodedImage?>(null);
            },
            () => throw new InvalidOperationException("Unexpected fallback."),
            cancellation.Token));
    }

    [Fact]
    public async Task DecoderExceptionIsNotTreatedAsAMiss()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ImageDecodePipeline.DecodeInOrderAsync(
            false,
            () => throw new InvalidOperationException("Unexpected fallback."),
            () => Task.FromException<NativeDecodedImage?>(new InvalidDataException()),
            CancellationToken.None));
    }
}
