using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class CloudHydrationReaderTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(CloudHydrationPolicy.MaxDownloadBytes + 1)]
    public async Task InvalidDeclarationDoesNotTouchStream(long size)
    {
        using var stream = new SimulatedStream(1);
        var result = await CloudHydrationReader.ReadAsync(stream, size, new Reports(), CancellationToken.None);
        Assert.Equal(CloudHydrationResult.LimitExceeded, result);
        Assert.Equal(0, stream.Reads);
    }

    [Theory]
    [InlineData(0, CloudHydrationResult.Completed)]
    [InlineData(100, CloudHydrationResult.LimitExceeded)]
    public async Task DetectsUndeclaredOverflowWithAtMostOneExtraByte(int extra, CloudHydrationResult expected)
    {
        using var stream = new SimulatedStream(CloudHydrationPolicy.MaxDownloadBytes + extra);
        var result = await CloudHydrationReader.ReadAsync(stream, 1, new Reports(), CancellationToken.None);
        Assert.Equal(expected, result);
        Assert.Equal(1, stream.LastRequested);
        Assert.Equal(CloudHydrationPolicy.MaxDownloadBytes + Math.Min(extra, 1), stream.Total);
    }

    [Fact]
    public async Task CancelFromProgressPreventsTheNextRead()
    {
        using var stream = new SimulatedStream(200_000);
        using var cancellation = new CancellationTokenSource();
        var reports = new Reports(cancellation.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CloudHydrationReader.ReadAsync(stream, 200_000, reports, cancellation.Token));
        Assert.Equal(1, stream.Reads);
        Assert.Equal((65536L, 200000L), reports.Last);
    }

    private sealed class Reports(Action? onReport = null) : IProgress<(long Downloaded, long Length)>
    {
        public (long, long) Last { get; private set; }

        public void Report((long Downloaded, long Length) value)
        {
            Last = value;
            onReport?.Invoke();
        }
    }

    // Simulate a large cloud object without allocating or downloading its contents.
    private sealed class SimulatedStream(long size) : MemoryStream
    {
        public int Reads { get; private set; }
        public int LastRequested { get; private set; }
        public long Total { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            LastRequested = buffer.Length;
            int count = (int)Math.Min(buffer.Length, size - Total);
            Total += count;
            return ValueTask.FromResult(count);
        }
    }
}
