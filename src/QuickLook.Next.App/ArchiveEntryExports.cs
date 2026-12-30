using System.IO;
using Microsoft.Win32.SafeHandles;

namespace QuickLook.Next.App;

/// <summary>
/// A file from an archive under its own name, for one other program. It is deleted with its owner, unless
/// somebody took it.
/// </summary>
internal sealed class ArchiveEntryExport(string path, long length, ArchiveEntryExports exports) : IDisposable
{
    public string Path { get; } = path;
    public long Length { get; } = length;

    /// <summary>Another program may change its copy, so nobody else gets this one.</summary>
    public bool Taken { get; private set; }

    /// <summary>Another program has the file now and may still read it after the preview has closed.</summary>
    public void HandOver()
    {
        if (Taken)
            return;
        Taken = true;
        exports.Keep(this);
    }

    /// <summary>For a use of our own that may outlast the preview. The copy is deleted at its end.</summary>
    public IDisposable Claim()
    {
        Taken = true;
        return new Claimed(Path);
    }

    public void Dispose()
    {
        if (!Taken)
            _ = TemporaryEntryCleanup.DeleteAsync(Path);
    }

    private sealed class Claimed(string path) : IDisposable
    {
        public void Dispose() => _ = TemporaryEntryCleanup.DeleteAsync(path);
    }
}

/// <summary>
/// UI dispatcher only. One copy for all that only may need it: most presses on a file are no drags, and a
/// drag that had to wait is tried again. Whoever comes after it was taken gets a new one.
/// </summary>
internal sealed class SharedArchiveExport(Func<Task<ArchiveEntryExport>> create) : IDisposable
{
    private Task<ArchiveEntryExport>? _export;

    public Task<ArchiveEntryExport> GetAsync(CancellationToken token)
    {
        if (_export is not { } export || export.IsFaulted || export.IsCanceled
            || (export.IsCompletedSuccessfully && (export.Result.Taken || !File.Exists(export.Result.Path))))
            _export = export = create();
        return export.WaitAsync(token);
    }

    public void Dispose()
        => _export?.ContinueWith(static export =>
        {
            if (export.IsCompletedSuccessfully)
                export.Result.Dispose();
            else
                _ = export.Exception;
        }, TaskScheduler.Default);
}

/// <summary>
/// Makes the files that leave an archive. No program tells when it has read one, so they stay for a while:
/// only the latest, within a fixed space, and none for more than a day. Those of earlier runs count as well.
/// </summary>
/// <param name="root">Found only when it is needed, away from the dispatcher.</param>
internal sealed class ArchiveEntryExports(Lazy<string> root, int maxFiles = 32, long maxBytes = 512L * 1024 * 1024)
{
    private const int BufferSize = 1024 * 1024;

    private readonly record struct Kept(string Path, long Length);

    private readonly object _disk = new();
    private readonly Queue<Kept> _kept = new(); // Also the lock for itself and the size.
    private long _keptBytes;
    private bool _foundEarlier;

    /// <summary>Applies the limits to what lies on the disk. Not for the dispatcher.</summary>
    public void CleanUp()
    {
        lock (_disk)
        {
            TemporaryEntryCleanup.DeleteLeftovers(root.Value, DateTime.UtcNow);
            if (!_foundEarlier)
            {
                // Before the first file of this run, so that all of them are older than it.
                foreach (var file in TemporaryEntryCleanup.FindEntries(root.Value))
                    Add(new Kept(file.FullName, file.Length));
                _foundEarlier = true;
            }
            Kept[] known;
            lock (_kept)
                known = [.. _kept];
            var gone = known.Where(file => !File.Exists(file.Path)).ToHashSet();
            lock (_kept)
            {
                for (int left = _kept.Count; left > 0; left--)
                {
                    var file = _kept.Dequeue();
                    if (gone.Contains(file))
                        _keptBytes -= file.Length;
                    else
                        _kept.Enqueue(file);
                }
            }
        }
        Trim();
    }

    /// <param name="source">The extracted file itself. Its path plays no part.</param>
    /// <param name="zone">Where the archive came from, or null if Windows did not mark it.</param>
    public Task<ArchiveEntryExport> CreateAsync(
        SafeFileHandle source, long length, string entryPath, int? zone, CancellationToken token)
        => Task.Run(() => Create(source, length, entryPath, zone, token), token);

    private ArchiveEntryExport Create(
        SafeFileHandle source, long length, string entryPath, int? zone, CancellationToken token)
    {
        CleanUp();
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
        Add(new Kept(export.Path, export.Length));
        Trim();
    }

    private void Add(Kept file)
    {
        lock (_kept)
        {
            _kept.Enqueue(file);
            _keptBytes += file.Length;
        }
    }

    private void Trim()
    {
        while (true)
        {
            Kept oldest;
            lock (_kept)
            {
                if (_kept.Count <= 1 || (_kept.Count <= maxFiles && _keptBytes <= maxBytes))
                    return;
                oldest = _kept.Dequeue();
                _keptBytes -= oldest.Length;
            }
            _ = TemporaryEntryCleanup.DeleteAsync(oldest.Path);
        }
    }
}
