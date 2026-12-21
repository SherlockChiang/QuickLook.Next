using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewHostPrewarmerTests
{
    [Fact]
    public async Task RunAsyncStaggersRasterThenParserWithExpectedDelays()
    {
        var events = new List<string>();

        await PreviewHostPrewarmer.RunAsync(
            _ =>
            {
                events.Add("start:raster");
                return Task.CompletedTask;
            },
            _ =>
            {
                events.Add("start:parser");
                return Task.CompletedTask;
            },
            CancellationToken.None,
            (ms, _) =>
            {
                events.Add($"delay:{ms}");
                return Task.CompletedTask;
            },
            (host, ex) => events.Add($"error:{host}:{ex.Message}"));

        Assert.Equal(
            ["delay:1500", "start:raster", "delay:500", "start:parser"],
            events);
    }

    [Fact]
    public async Task FailureInOneHostIsReportedWithoutStoppingSubsequentHost()
    {
        var events = new List<string>();

        await PreviewHostPrewarmer.RunAsync(
            _ => Task.FromException(new InvalidOperationException("raster-down")),
            _ =>
            {
                events.Add("start:parser");
                return Task.CompletedTask;
            },
            CancellationToken.None,
            (ms, _) =>
            {
                events.Add($"delay:{ms}");
                return Task.CompletedTask;
            },
            (host, ex) => events.Add($"error:{host}:{ex.Message}"));

        Assert.Equal(
            ["delay:1500", "error:RasterHost:raster-down", "delay:500", "start:parser"],
            events);
    }

    [Fact]
    public async Task CancellationStopsBeforeNextHostWithoutReportingError()
    {
        using var cts = new CancellationTokenSource();
        var events = new List<string>();

        await PreviewHostPrewarmer.RunAsync(
            _ =>
            {
                events.Add("start:raster");
                cts.Cancel();
                return Task.FromCanceled(cts.Token);
            },
            _ =>
            {
                events.Add("start:parser");
                return Task.CompletedTask;
            },
            cts.Token,
            (ms, token) =>
            {
                token.ThrowIfCancellationRequested();
                events.Add($"delay:{ms}");
                return Task.CompletedTask;
            },
            (host, ex) => events.Add($"error:{host}:{ex.Message}"));

        Assert.Equal(["delay:1500", "start:raster"], events);
    }
}
