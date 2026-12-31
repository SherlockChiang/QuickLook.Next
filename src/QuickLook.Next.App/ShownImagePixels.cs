using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// The picture on screen, as it was when the user asked for it. Still images are decoded again at full size by
/// RasterHost; of an animation it is the frame on screen.
/// </summary>
internal sealed class ShownImagePixels
{
    private readonly RasterHostSupervisor? _host;
    private readonly string? _requestId;
    private readonly (byte[] Bgra, int Width, int Height)? _frame;

    private ShownImagePixels(
        ImageViewPresenter image, RasterHostSupervisor? host, string? requestId, (byte[], int, int)? frame)
    {
        (_host, _requestId, _frame) = (host, requestId, frame);
        (QuarterTurns, Source, HasTransparency) = (image.QuarterTurns, image.View.SourcePixels, image.HasTransparency);
    }

    public int QuarterTurns { get; }

    /// <summary>The size of the whole image in the file, before any turn.</summary>
    public (int Width, int Height) Source { get; }

    public bool HasTransparency { get; }

    public static ShownImagePixels? Capture(
        PreviewSession session, PreviewImageInput input, AnimatedImagePreviewPresenter animated, Func<RasterHostSupervisor> getHost)
    {
        if (input.Active is not ImageViewPresenter image)
            return null;
        // An animation has all its frames here; its host request ended when playback began.
        if (ReferenceEquals(image, animated))
            return new(image, null, null, animated.TryCopyFrame(out byte[] frame, out int width, out int height)
                ? (frame, width, height) : null);
        return session.CurrentRequestId is { } requestId ? new(image, getHost(), requestId, null) : null;
    }

    /// <summary>Reads on a worker thread. Null if the picture cannot be read any more.</summary>
    /// <param name="region">The part to read, before any turn, or null for the whole.</param>
    public async Task<T?> ReadAsync<T>(ImageRegion? region, ImagePixelsReader<T> read, CancellationToken token)
        where T : class
    {
        if (_host is not null)
            return await _host.ReadImagePixelsAsync(_requestId!, region, read, token);
        return _frame is not { } shown ? null : await Task.Run(() =>
        {
            var (bgra, width, height) = region?.CutFrom(shown.Bgra, shown.Width, shown.Height) ?? shown;
            return read(bgra, width, height);
        }, token);
    }

    /// <summary>What the file says about the photo. An animation has nothing of interest.</summary>
    public async Task<Contracts.ImageMetadata?> ReadMetadataAsync(CancellationToken token)
    {
        try { return _host is null ? null : await _host.GetImageMetadataAsync(_requestId!, token); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagLog.Write("App", "image metadata unavailable: " + ex.GetType().Name);
            return null;
        }
    }
}
