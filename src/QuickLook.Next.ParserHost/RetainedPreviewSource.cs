using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.ParserHost;

[Flags]
internal enum RetainedPreviewFollowUps
{
    None = 0,
    ArchiveEntry = 1,
    OfficeHero = 2,
    PackageHero = 4,
    OfficeLayoutImage = 8,
    OfficePages = 16,
    FontSample = 32,
}

internal sealed class RetainedPreviewSource(
    SafeFileHandle handle,
    long length,
    string logicalName,
    string sourceKind,
    RetainedPreviewFollowUps followUps,
    IReadOnlyDictionary<string, long>? officeLayoutImages = null) : IDisposable
{
    // No package this host reads has more entries, so the pages of one document cannot name more.
    private const int MaxOfficeLayoutImages = 8_192;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _officeLayoutImages =
        officeLayoutImages is null
            ? new Dictionary<string, long>(StringComparer.Ordinal)
            : new Dictionary<string, long>(officeLayoutImages, StringComparer.Ordinal);
    // The document that stays parsed for this preview's page requests, from the first one on.
    private ulong _openPages;
    private bool _disposed;

    public SafeFileHandle Handle { get; } = handle;
    public long Length { get; } = length;
    public string LogicalName { get; } = logicalName;
    public string SourceKind { get; } = sourceKind;
    public RetainedPreviewFollowUps FollowUps { get; } = followUps;

    /// <summary>Lets the App ask for the pictures of pages that followed the first ones.</summary>
    public bool TryAddOfficeLayoutImages(IReadOnlyDictionary<string, long> images)
    {
        lock (_gate)
        {
            if (_disposed || (FollowUps & RetainedPreviewFollowUps.OfficePages) == 0)
                return false;
            int added = 0;
            foreach ((string imageRef, long byteLength) in images)
            {
                if (!_officeLayoutImages.TryGetValue(imageRef, out long knownLength))
                    added++;
                else if (knownLength != byteLength)
                    return false;
            }
            if (_officeLayoutImages.Count + added > MaxOfficeLayoutImages)
                return false;
            foreach ((string imageRef, long byteLength) in images)
                _officeLayoutImages[imageRef] = byteLength;
            return true;
        }
    }

    public bool TryAcquireOfficeLayoutImage(
        string imageRef,
        out long imageByteLength,
        out RetainedPreviewSourceLease? lease)
    {
        lock (_gate)
        {
            imageByteLength = 0;
            lease = null;
            if (_disposed
                || Handle.IsClosed
                || Handle.IsInvalid
                || SourceKind != "office"
                || (FollowUps & RetainedPreviewFollowUps.OfficeLayoutImage) == 0
                || !_officeLayoutImages.TryGetValue(imageRef, out imageByteLength))
            {
                return false;
            }

            try
            {
                var leaseHandle = WindowsHandleTransfer.ReopenReadOnlyFile(Handle, Length);
                lease = new RetainedPreviewSourceLease(leaseHandle, Length, LogicalName);
                return true;
            }
            catch
            {
                imageByteLength = 0;
                return false;
            }
        }
    }

    public bool TryAcquire(
        RetainedPreviewFollowUps followUp,
        out RetainedPreviewSourceLease? lease)
    {
        lock (_gate)
        {
            lease = null;
            if (_disposed
                || Handle.IsClosed
                || Handle.IsInvalid
                || (FollowUps & followUp) != followUp
                || !AllowsSourceKind(followUp))
            {
                return false;
            }

            try
            {
                var leaseHandle = WindowsHandleTransfer.ReopenReadOnlyFile(Handle, Length);
                if (followUp == RetainedPreviewFollowUps.OfficePages && _openPages == 0)
                    _openPages = ParserNativePreview.OpenOfficePages();
                lease = new RetainedPreviewSourceLease(leaseHandle, Length, LogicalName, _openPages);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private bool AllowsSourceKind(RetainedPreviewFollowUps followUp)
        => followUp switch
        {
            RetainedPreviewFollowUps.ArchiveEntry => SourceKind is "archive" or "ebook",
            RetainedPreviewFollowUps.OfficeHero => SourceKind == "office",
            RetainedPreviewFollowUps.PackageHero => SourceKind == "package",
            RetainedPreviewFollowUps.OfficeLayoutImage => SourceKind == "office",
            RetainedPreviewFollowUps.OfficePages => SourceKind == "office",
            RetainedPreviewFollowUps.FontSample => SourceKind == "font",
            _ => false,
        };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Handle.Dispose();
            if (_openPages != 0)
                ParserNativePreview.CloseOfficePages(_openPages);
        }
    }
}

internal sealed class RetainedPreviewSourceLease(
    SafeFileHandle handle,
    long length,
    string logicalName,
    ulong openPages = 0) : IDisposable
{
    private int _disposed;

    public SafeFileHandle Handle { get; } = handle;
    public long Length { get; } = length;
    public string LogicalName { get; } = logicalName;
    /// <summary>For the page requests of an Office preview; zero for any other follow-up.</summary>
    public ulong OpenPages { get; } = openPages;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            Handle.Dispose();
    }
}
