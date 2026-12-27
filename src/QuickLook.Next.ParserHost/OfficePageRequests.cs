using System.Collections.Concurrent;
using System.Text;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.ParserHost;

/// <summary>
/// Lays out further pages of the open Office preview from its retained HANDLE. The pictures of those
/// pages join the parent's list before the App hears of them, so it can ask for them like the first.
/// </summary>
internal sealed class OfficePageRequests(
    PipeChannel channel,
    ConcurrentDictionary<string, CancellationTokenSource> requests,
    ConcurrentDictionary<string, RetainedPreviewSource> sources)
{
    // The App waits for one answer at a time; the others are requests it has just given up.
    private const int MaxRequestsPerParent = 4;
    private readonly ConcurrentDictionary<string, string> _parents = new(StringComparer.Ordinal);
    // Laying out a large document can take a good part of the host's memory limit.
    private readonly SemaphoreSlim _layoutGate = new(1, 1);

    public static bool HasMorePages(OfficeLayout? layout)
        => layout is { LayoutKind: "document" or "presentation" }
            && layout.RepresentedPageCount > layout.Pages.Length;

    /// <summary>Starts a request. Only the control loop calls this, one message at a time.</summary>
    public async Task OpenAsync(OfficePagesOpen open)
    {
        if (string.Equals(open.RequestId, open.ParentPreviewRequestId, StringComparison.Ordinal)
            || !OfficePagesJson.IsValidRequest(open.FirstPage, open.PageCount))
        {
            await channel.SendAsync(new PreviewError(open.RequestId, "Invalid Office page request."));
            return;
        }
        if (_parents.Count(pair => pair.Value == open.ParentPreviewRequestId) >= MaxRequestsPerParent)
        {
            await channel.SendAsync(new PreviewError(
                open.RequestId,
                "Too many Office page requests are active for this preview."));
            return;
        }
        if (!sources.TryGetValue(open.ParentPreviewRequestId, out RetainedPreviewSource? parent)
            || !parent.TryAcquire(RetainedPreviewFollowUps.OfficePages, out RetainedPreviewSourceLease? lease)
            || lease is null)
        {
            await channel.SendAsync(new PreviewError(open.RequestId, "Parent Office preview is unavailable."));
            return;
        }

        var cancellation = new CancellationTokenSource();
        if (!requests.TryAdd(open.RequestId, cancellation))
        {
            lease.Dispose();
            cancellation.Dispose();
            await channel.SendAsync(new PreviewError(open.RequestId, "Duplicate request ID."));
            return;
        }
        _parents[open.RequestId] = open.ParentPreviewRequestId;
        _ = Task.Run(() => LayOutAsync(open, parent, lease, cancellation.Token));
    }

    public void CancelForParent(string parentRequestId)
    {
        foreach ((string requestId, string parent) in _parents)
        {
            if (!string.Equals(parent, parentRequestId, StringComparison.Ordinal)
                || !requests.TryGetValue(requestId, out CancellationTokenSource? cancellation))
            {
                continue;
            }
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task LayOutAsync(
        OfficePagesOpen open,
        RetainedPreviewSource parent,
        RetainedPreviewSourceLease lease,
        CancellationToken cancellationToken)
    {
        bool entered = false;
        try
        {
            await _layoutGate.WaitAsync(cancellationToken);
            entered = true;
            var result = ParserNativePreview.TryPreviewOfficePagesHandle(
                lease.Handle,
                lease.Length,
                lease.LogicalName,
                lease.OpenPages,
                open.FirstPage,
                open.PageCount,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Status != NativeAbi.StatusOk || result.Json is null)
            {
                DiagLog.Write(
                    "ParserHost",
                    $"native Office pages failed request={open.RequestId} status={result.Status}");
                await channel.SendAsync(new PreviewError(
                    open.RequestId,
                    ParserNativePreview.DescribeHandleFailure(result.Status)));
                return;
            }
            if (!OfficePagesJson.TryParse(
                    result.Json,
                    open.FirstPage,
                    open.PageCount,
                    out OfficeLayout? layout,
                    out string? error))
            {
                DiagLog.Write("ParserHost", $"invalid native Office pages request={open.RequestId}: {error}");
                await channel.SendAsync(PreviewError.InternalFailure(open.RequestId, "native-json"));
                return;
            }
            if (!TryCollectOfficeLayoutImages(layout, out Dictionary<string, long> images)
                || !parent.TryAddOfficeLayoutImages(images))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await channel.SendAsync(new PreviewError(
                    open.RequestId,
                    "Native Office pages returned invalid image references."));
                return;
            }
            await channel.SendAsync(new OfficePagesReady(open.RequestId, layout!));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagLog.Write("ParserHost", $"Office pages failed request={open.RequestId}: {ex}");
            try { await channel.SendAsync(PreviewError.InternalFailure(open.RequestId, "office-pages")); } catch { }
        }
        finally
        {
            if (entered)
                _layoutGate.Release();
            lease.Dispose();
            _parents.TryRemove(open.RequestId, out _);
            if (requests.TryRemove(open.RequestId, out CancellationTokenSource? current))
                current.Dispose();
        }
    }

    /// <summary>The pictures a layout names with their stored sizes, or false when any is not a plain reference.</summary>
    public static bool TryCollectOfficeLayoutImages(OfficeLayout? layout, out Dictionary<string, long> images)
    {
        images = new Dictionary<string, long>(StringComparer.Ordinal);
        if (layout is null)
            return true;

        foreach (OfficeLayoutItem item in OfficeLayoutItems.Enumerate(layout))
        {
            if (item.ImageRef is null && item.ImageByteLength == 0)
                continue;
            if (item.ImageRef is null
                || !string.Equals(item.Kind, "image", StringComparison.OrdinalIgnoreCase)
                || !ParserNativePreview.IsCanonicalOfficeImageRef(item.ImageRef)
                || Encoding.UTF8.GetByteCount(item.ImageRef) > NativeAbi.MaxOfficeImageRefUtf8Bytes
                || item.ImageByteLength is <= 0 or > NativeAbi.MaxOfficeImageSourceBytes
                || (images.TryGetValue(item.ImageRef, out long knownLength) && knownLength != item.ImageByteLength)
                || (!images.ContainsKey(item.ImageRef) && images.Count >= NativeAbi.MaxOfficeImageReferences))
            {
                images.Clear();
                return false;
            }
            images[item.ImageRef] = item.ImageByteLength;
        }
        return true;
    }
}
