using System.IO;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal interface IPreviewFileProbe
{
    bool SupportsHandleProbe { get; }
    FileProbe? ProbeFile(string path);
    FileProbe? ProbeFileHandle(SafeFileHandle sourceHandle, long expectedLength, string logicalPath);
}

internal sealed class PreviewInputPreparer(IPreviewFileProbe native)
{
    public PreparedPreviewInput Prepare(string path, bool metadataOnly)
    {
        if (metadataOnly)
        {
            return new PreparedPreviewInput(path,
                FallbackFileProbe.CreateMetadataOnlyProbe(path),
                null,
                0,
                "cloud-metadata");
        }

        if (Directory.Exists(path))
        {
            return new PreparedPreviewInput(path,
                native.ProbeFile(path) ?? BuildProbe(path),
                null,
                0,
                "path-directory");
        }

        if (!native.SupportsHandleProbe)
        {
            DiagLog.Write(
                "App",
                $"preview probe compatibility fallback: reason=missing-handle-capability; path={path}");
            return new PreparedPreviewInput(path,
                native.ProbeFile(path) ?? BuildProbe(path),
                null,
                0,
                "path-compatibility");
        }

        (SafeFileHandle Handle, long Length) pinned;
        try
        {
            pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
        }
        catch (Exception ex) when (
            ex is System.ComponentModel.Win32Exception
                or IOException
                or UnauthorizedAccessException
                or InvalidDataException
                or NotSupportedException
                or ArgumentException)
        {
            DiagLog.Write(
                "App",
                $"preview probe compatibility fallback: reason=pin-failed; type={ex.GetType().Name}; path={path}");
            return new PreparedPreviewInput(path,
                native.ProbeFile(path) ?? BuildProbe(path),
                null,
                0,
                "path-compatibility");
        }

        try
        {
            FileProbe probe = native.ProbeFileHandle(
                    pinned.Handle,
                    pinned.Length,
                    path)
                ?? throw new InvalidDataException("Native HANDLE probe returned no result.");
            if (probe.Size != pinned.Length)
                throw new InvalidDataException("Native HANDLE probe length did not match its pinned source.");
            return new PreparedPreviewInput(path, probe, pinned.Handle, pinned.Length, "pinned-handle");
        }
        catch
        {
            pinned.Handle.Dispose();
            throw;
        }
    }

    private static FileProbe BuildProbe(string path)
    {
        if (Directory.Exists(path))
        {
            long modified = 0;
            try { modified = new DateTimeOffset(new DirectoryInfo(path).LastWriteTimeUtc).ToUnixTimeSeconds(); } catch { }
            return new FileProbe(path, "", [])
            {
                Kind = "folder",
                ModifiedUnix = modified,
            };
        }

        byte[] magic = new byte[64];
        try
        {
            using var fs = System.IO.File.OpenRead(path);
            int n = fs.Read(magic, 0, magic.Length);
            if (n < magic.Length) Array.Resize(ref magic, n);
        }
        catch { /* probe is best-effort in the scaffold; the real probe comes from native */ }
        long size = 0;
        try { size = new FileInfo(path).Length; } catch { }
        string extension = System.IO.Path.GetExtension(path);
        return new FileProbe(path, extension, magic)
        {
            Kind = extension.Equals(".svg", StringComparison.OrdinalIgnoreCase)
                ? "image"
                : FallbackFileProbe.IsText(path, magic, isEmptyFile: size == 0 && System.IO.File.Exists(path)) ? "text" : "unknown",
            Size = size,
        };
    }
}

// The opening operation owns both handles until the host send or PDF text handoff.
// A consumed pinned input must never become a path compatibility input.
internal sealed class PreparedPreviewInput(
    string path, FileProbe probe, SafeFileHandle? handle, long length, string authority) : IDisposable
{
    private SafeFileHandle? _handle = handle;
    private SafeFileHandle? _pdfText;
    private SafeFileHandle? _pdfDocument;
    public string Path { get; } = path;
    public FileProbe Probe { get; } = probe;
    public long Length { get; } = length;
    public string Authority { get; } = authority;
    public bool IsPinned { get; } = handle is not null;

    public SafeFileHandle TakeSource()
        => Interlocked.Exchange(ref _handle, null)
            ?? throw new InvalidOperationException("Preview source has already been consumed.");

    public void RetainPdfTextSource()
    {
        if (!Probe.Kind.Equals("pdf", StringComparison.OrdinalIgnoreCase)
            || Length > NativeAbi.MaxPdfTextInputBytes || _pdfText is not null)
            return;

        SafeFileHandle source = _handle ?? throw new InvalidOperationException("Missing pinned PDF source.");
        try
        {
            _pdfText = WindowsHandleTransfer.ReopenReadOnlyFile(source, Length);
            _pdfDocument = WindowsHandleTransfer.ReopenReadOnlyFile(source, Length);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            DiagLog.Write("App", "optional PDF text source unavailable: " + ex.Message);
        }
    }

    public void TransferPdfTextSource(PdfTextController controller)
    {
        if (_pdfText is null)
            return;
        controller.SetSource(_pdfText, Length, Path);
        _pdfText = null;
    }

    public void TransferPdfDocumentSource(PdfDocumentSource document, int pageCount)
    {
        if (_pdfDocument is null)
            return;
        document.SetSource(_pdfDocument, Length, Path, pageCount);
        _pdfDocument = null;
    }

    public void Dispose()
    {
        _pdfText?.Dispose();
        _pdfText = null;
        _pdfDocument?.Dispose();
        _pdfDocument = null;
        Interlocked.Exchange(ref _handle, null)?.Dispose();
    }
}
