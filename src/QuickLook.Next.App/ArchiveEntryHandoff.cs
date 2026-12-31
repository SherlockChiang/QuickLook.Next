using System.IO;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>UI dispatcher only. A file taken out of an archive for its preview, which owns it.</summary>
/// <param name="path">Where it lies meanwhile, under a name that is safe on this computer.</param>
/// <param name="zone">Where the archive came from, or null if Windows did not mark it.</param>
internal sealed class ArchiveEntryHandoff(
    string requestId,
    string path,
    FileStream anchor,
    string entryPath,
    int? zone) : IDisposable
{
    private FileStream? _anchor = anchor;
    private long _length;
    private SharedArchiveExport? _export;

    public string RequestId { get; } = requestId;
    public string Path { get; } = path;
    public string EntryPath { get; } = entryPath;
    public int? Zone { get; } = zone;
    public SafeFileHandle OutputHandle
        => _anchor?.SafeFileHandle
            ?? throw new ObjectDisposedException(nameof(ArchiveEntryHandoff));

    public bool SealReadOnly(long expectedLength)
    {
        if (expectedLength is < 0 or > NativeAbi.MaxArchiveEntryOutputBytes)
            return false;
        FileStream? writer = _anchor;
        if (writer is null || !writer.CanWrite)
            return false;

        SafeFileHandle? transitional = null;
        SafeFileHandle? readOnly = null;
        try
        {
            if (writer.Length != expectedLength)
                return false;
            transitional = WindowsHandleTransfer.ReopenTransitionalReadOnlyFile(
                writer.SafeFileHandle,
                expectedLength);
            writer.Dispose();
            _anchor = null;
            readOnly = WindowsHandleTransfer.ReopenReadOnlyFile(transitional, expectedLength);
            transitional.Dispose();
            transitional = null;
            _anchor = new FileStream(readOnly, FileAccess.Read);
            readOnly = null;
            _length = expectedLength;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException
                                   or System.ComponentModel.Win32Exception
                                   or IOException
                                   or ObjectDisposedException
                                   or UnauthorizedAccessException
                                   or NotSupportedException
                                   or OverflowException)
        {
            return false;
        }
        finally
        {
            transitional?.Dispose();
            readOnly?.Dispose();
        }
    }

    public long Length => _length;

    /// <summary>A new file with the content and the mark. Nothing stays of it if that fails.</summary>
    public Task WriteAsync(string target, CancellationToken token)
    {
        var (source, length) = (OutputHandle, _length);
        return Task.Run(() => ArchiveEntryExports.Write(source, length, target, Zone, token), token);
    }

    /// <summary>A copy under its own name, which belongs to the caller.</summary>
    public Task<ArchiveEntryExport> CopyAsync(ArchiveEntryExports exports, CancellationToken token)
        => exports.CreateAsync(OutputHandle, _length, EntryPath, Zone, token);

    /// <summary>The same for the shown file. It is deleted with the preview, unless somebody took it.</summary>
    public Task<ArchiveEntryExport> ExportAsync(ArchiveEntryExports exports, CancellationToken token)
        => (_export ??= new SharedArchiveExport(() => CopyAsync(exports, CancellationToken.None))).GetAsync(token);

    public void Dispose()
    {
        Interlocked.Exchange(ref _anchor, null)?.Dispose();
        _export?.Dispose();
        _ = TemporaryEntryCleanup.DeleteAsync(Path);
    }
}
