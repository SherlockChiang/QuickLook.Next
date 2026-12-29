using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal interface IImagePrefetchHost
{
    bool ImagePrefetchSupported { get; }

    // Owns the source handle from the call on. False means the image is not worth another try. Throws
    // if no host received the image.
    Task<bool> PrefetchImageAsync(
        string path, FileProbe probe, SafeFileHandle source,
        uint targetWidth, uint targetHeight, CancellationToken cancellationToken);
}

// UI dispatcher only. Once an image is shown, has the host decode its two neighbors, one at a time
// and first in the direction the user is moving. The next open reuses the pixels if they match.
internal sealed class ImagePrefetchController(
    PreviewSession session,
    CancellationToken lifetime,
    IImagePrefetchHost host,
    Func<int, CancellationToken, Task<string?>> findNeighbor,
    Func<string, Task<PreparedPreviewInput?>> openNeighbor,
    Func<(uint Width, uint Height)> getTargetSize)
{
    private const int MaxSkippedPaths = 256;

    // Files the host could not prefetch, including any that took the host down with them.
    private readonly HashSet<string> _skipped = new(StringComparer.OrdinalIgnoreCase);
    private string? _previous;
    private string? _next;
    private int _direction = 1;

    public async Task ScheduleAsync(string requestId)
    {
        if (!session.IsCurrentRequest(requestId) || session.CurrentPath is not { } path)
            return;

        if (IsSamePath(path, _next))
            _direction = 1;
        else if (IsSamePath(path, _previous))
            _direction = -1;
        (_previous, _next) = (null, null);
        if (!host.ImagePrefetchSupported)
            return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(session.Token, lifetime);
        CancellationToken token = cancellation.Token;
        bool IsCurrent() => !token.IsCancellationRequested && session.IsCurrentRequest(requestId);
        string? first = null;
        foreach (int delta in new[] { _direction, -_direction })
        {
            try
            {
                string? neighbor = await findNeighbor(delta, token);
                if (!IsCurrent())
                    return;
                if (delta > 0)
                    _next = neighbor;
                else
                    _previous = neighbor;
                if (neighbor is null || IsSamePath(neighbor, path) || IsSamePath(neighbor, first)
                    || _skipped.Contains(neighbor))
                    continue;

                first = neighbor;
                using PreparedPreviewInput? input = await openNeighbor(neighbor);
                if (!IsCurrent())
                    return;
                if (input is null)
                    continue;

                var target = getTargetSize();
                bool decoded = await host.PrefetchImageAsync(
                    neighbor, input.Probe, input.TakeSource(), target.Width, target.Height, token);
                if (!IsCurrent())
                    return;
                DiagLog.Write("App", $"image prefetch; decoded={decoded}; path={neighbor}");
                if (!decoded)
                    Skip(neighbor);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The file may be in use or already gone. Opening it reports the real error.
                DiagLog.Write("App", "image prefetch skipped: " + ex.Message);
            }
        }
    }

    // Runs off the UI thread. Null means a file that is not worth decoding early. Unlike a preview,
    // this shares delete access and has no path fallback: a guess must not get in anyone's way.
    public static PreparedPreviewInput? OpenNeighbor(IPreviewFileProbe native, string path, bool reducedMotion, bool allowPdf = false)
    {
        if (!native.SupportsHandleProbe || CloudFileStatus.MayRequireHydration(path))
            return null;

        var source = WindowsHandleTransfer.OpenReadOnlyFile(path);
        PreparedPreviewInput? input = null;
        try
        {
            if (native.ProbeFileHandle(source.Handle, source.Length, path) is { } probe
                && probe.Size == source.Length
                && ((allowPdf && probe.Kind == "pdf" && source.Length is > 0 and <= 64L * 1024 * 1024)
                    || (probe.Kind.Equals("image", StringComparison.OrdinalIgnoreCase)
                        && !PreviewRoutePlanner.PlanForProbe(probe, mayRequireHydration: false, reducedMotion).PrepareAnimation)))
            {
                input = new PreparedPreviewInput(path, probe, source.Handle, source.Length, "prefetch-handle");
            }
            return input;
        }
        finally
        {
            if (input is null)
                source.Handle.Dispose();
        }
    }

    private void Skip(string path)
    {
        if (_skipped.Count >= MaxSkippedPaths)
            _skipped.Clear();
        _skipped.Add(path);
    }

    private static bool IsSamePath(string? left, string? right)
        => left is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
