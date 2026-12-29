using System.IO;
using Microsoft.Win32.SafeHandles;

namespace QuickLook.Next.App;

/// <summary>
/// A file from an archive under its own name, for other programs. It is deleted with its owner, unless
/// another program got it.
/// </summary>
internal sealed class ArchiveEntryExport(string path, long length, ArchiveEntryExports exports) : IDisposable
{
    private bool _handedOver;

    public string Path { get; } = path;
    public long Length { get; } = length;

    public void HandOver()
    {
        if (_handedOver)
            return;
        _handedOver = true;
        exports.Keep(this);
    }

    public void Dispose()
    {
        if (!_handedOver)
            _ = TemporaryEntryCleanup.DeleteAsync(Path);
    }
}

/// <summary>
/// UI dispatcher only. Makes the files that leave an archive. No program tells when it has read one, so they
/// stay for a while: only the latest, within a fixed space, and none for more than a day.
/// </summary>
/// <param name="root">Found only when it is needed, away from the dispatcher.</param>
internal sealed class ArchiveEntryExports(Lazy<string> root, int maxFiles = 32, long maxBytes = 512L * 1024 * 1024)
{
    private const int BufferSize = 1024 * 1024;

    private readonly Queue<ArchiveEntryExport> _kept = new();
    private long _keptBytes;

    /// <summary>What an earlier run left, or this one long ago.</summary>
    public void DeleteLeftovers() => TemporaryEntryCleanup.DeleteLeftovers(root.Value, DateTime.UtcNow);

    /// <param name="source">The extracted file itself. Its path plays no part.</param>
    /// <param name="zone">Where the archive came from, or null if Windows did not mark it.</param>
    public Task<ArchiveEntryExport> CreateAsync(
        SafeFileHandle source, long length, string entryPath, int? zone, CancellationToken token)
        => Task.Run(() => Create(source, length, entryPath, zone, token), token);

    private ArchiveEntryExport Create(
        SafeFileHandle source, long length, string entryPath, int? zone, CancellationToken token)
    {
        DeleteLeftovers();
        CreateFolder(root.Value);
        string folder = Path.Combine(root.Value, Guid.NewGuid().ToString("N"));
        CreateFolder(folder);
        string path = ArchiveExportName.PathIn(folder, entryPath);
        try
        {
            using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 0))
            {
                // Before the content, so that the file never exists without its mark.
                if (zone is { } mark)
                    FileZoneMark.Write(path, mark);
                var buffer = new byte[(int)Math.Min(BufferSize, Math.Max(length, 1))];
                for (long done = 0; done < length;)
                {
                    token.ThrowIfCancellationRequested();
                    int count = RandomAccess.Read(source, buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - done)), done);
                    if (count == 0)
                        throw new EndOfStreamException();
                    target.Write(buffer, 0, count);
                    done += count;
                }
            }
            return new ArchiveEntryExport(path, length, this);
        }
        catch
        {
            _ = TemporaryEntryCleanup.DeleteAsync(path);
            throw;
        }
    }

    private static void CreateFolder(string path)
    {
        if ((Directory.CreateDirectory(path).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The folder for files from archives cannot be a link.");
    }

    internal void Keep(ArchiveEntryExport export)
    {
        _kept.Enqueue(export);
        _keptBytes += export.Length;
        while (_kept.Count > 1 && (_kept.Count > maxFiles || _keptBytes > maxBytes))
        {
            var oldest = _kept.Dequeue();
            _keptBytes -= oldest.Length;
            _ = TemporaryEntryCleanup.DeleteAsync(oldest.Path);
        }
    }
}
