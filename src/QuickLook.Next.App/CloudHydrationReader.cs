using System.Diagnostics;
using System.IO;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal static class CloudHydrationReader
{
    // Declared size is advisory. Keep the extra byte probe at the limit even
    // when a provider reports a smaller file than it ultimately returns.
    public static async Task<CloudHydrationResult> ReadAsync(
        Stream stream, long declaredLength, IProgress<(long Downloaded, long Length)> progress,
        CancellationToken token)
    {
        if (!CloudHydrationPolicy.IsDeclaredLengthAllowed(declaredLength))
            return CloudHydrationResult.LimitExceeded;
        byte[] buffer = new byte[64 * 1024];
        long downloaded = 0;
        long lastProgress = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int nextRead = CloudHydrationPolicy.NextReadSize(downloaded, buffer.Length);
            if (nextRead == 0)
                return CloudHydrationResult.LimitExceeded;
            int read = await stream.ReadAsync(buffer.AsMemory(0, nextRead), token);
            if (read == 0)
                break;
            downloaded += read;
            if (downloaded > CloudHydrationPolicy.MaxDownloadBytes)
                return CloudHydrationResult.LimitExceeded;
            long now = Stopwatch.GetTimestamp();
            if (lastProgress == 0 || Stopwatch.GetElapsedTime(lastProgress, now) >= TimeSpan.FromMilliseconds(250))
            {
                lastProgress = now;
                progress.Report((downloaded, declaredLength));
            }
        }
        return CloudHydrationResult.Completed;
    }
}
