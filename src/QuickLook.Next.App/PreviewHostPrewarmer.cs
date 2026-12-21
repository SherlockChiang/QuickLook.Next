using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal static class PreviewHostPrewarmer
{
    public static async Task RunAsync(
        Func<CancellationToken, Task> startRaster,
        Func<CancellationToken, Task> startParser,
        CancellationToken cancellationToken,
        Func<int, CancellationToken, Task>? delayAsync = null,
        Action<string, Exception>? onFailure = null)
    {
        Func<int, CancellationToken, Task> delay =
            delayAsync ?? (static (ms, token) => Task.Delay(ms, token));
        Action<string, Exception> reportFailure =
            onFailure ?? (static (hostName, ex) => DiagLog.Write("App", $"{hostName} prewarm failed: {ex.Message}"));

        try
        {
            await delay(1500, cancellationToken);
            await PrewarmHostAsync("RasterHost", 750, () => startRaster(cancellationToken));
            await delay(500, cancellationToken);
            await PrewarmHostAsync("ParserHost", 500, () => startParser(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        async Task PrewarmHostAsync(string hostName, int warningMilliseconds, Func<Task> start)
        {
            try
            {
                using (DiagLog.TraceScope("App", $"{hostName} idle prewarm", warningMilliseconds))
                    await start();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                reportFailure(hostName, ex);
            }
        }
    }
}
