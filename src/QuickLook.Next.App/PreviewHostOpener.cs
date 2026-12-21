using System.IO;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal static class PreviewHostOpener
{
    public static PreviewHostOpen BeginParser(
        ParserHostSupervisor parser, PreparedPreviewInput input, TimeSpan? cloudTimeout)
    {
        var (id, completion) = input.IsPinned
            ? BeginPinnedParserOpen(parser, input.Path, input.Probe, input.TakeSource(), input.Length)
            : parser.BeginOpen(input.Path, input.Probe, cloudTimeout, recycleHostOnCancel: cloudTimeout.HasValue);
        return new(id, completion, parser.CloseAsync);
    }

    public static PreviewHostOpen BeginRaster(
        RasterHostSupervisor raster, PreparedPreviewInput input, TimeSpan? cloudTimeout,
        uint targetWidth, uint targetHeight, bool prepareAnimation)
    {
        if (input.IsPinned)
        {
            input.RetainPdfTextSource();
            var pinned = BeginPinnedRasterOpen(
                raster, input.Path, input.Probe, input.TakeSource(), input.Length,
                targetWidth, targetHeight, prepareAnimation);
            return new(pinned.RequestId, pinned.Completion, raster.CloseAsync);
        }

        var (id, completion) = raster.BeginOpen(
            input.Path, input.Probe, targetWidth, targetHeight, cloudTimeout,
            recycleHostOnCancel: cloudTimeout.HasValue, prepareAnimation: prepareAnimation);
        return new(id, completion, raster.CloseAsync);
    }

    private static bool IsParserHostPreview(FileProbe probe)
        => PreviewFormatPolicy.UsesParserHost(probe.Kind);

    private static (string RequestId, Task<ControlMessage> Completion) BeginPinnedParserOpen(
        ParserHostSupervisor parser,
        string path,
        FileProbe verifiedProbe,
        SafeFileHandle pinnedHandle,
        long pinnedLength)
    {
        (SafeFileHandle Handle, long Length)? wal = null;
        (SafeFileHandle Handle, long Length)? shm = null;
        try
        {
            if (verifiedProbe.Size != pinnedLength
                || !IsParserHostPreview(verifiedProbe))
            {
                throw new InvalidDataException("Pinned ParserHost input did not match its authoritative probe.");
            }
            if (verifiedProbe.Kind.Equals("database", StringComparison.OrdinalIgnoreCase))
            {
                if (IsSqliteMainDatabase(path, verifiedProbe))
                {
                    wal = WindowsHandleTransfer.TryOpenPinnedReadOnlyFile(path + "-wal");
                    shm = WindowsHandleTransfer.TryOpenPinnedReadOnlyFile(path + "-shm");
                }
                return parser.BeginOpenSqliteHandles(
                    path,
                    verifiedProbe,
                    pinnedHandle,
                    pinnedLength,
                    wal?.Handle,
                    wal?.Length ?? 0,
                    shm?.Handle,
                    shm?.Length ?? 0);
            }
            return parser.BeginOpenHandle(
                path,
                verifiedProbe,
                pinnedHandle,
                pinnedLength);
        }
        finally
        {
            shm?.Handle.Dispose();
            wal?.Handle.Dispose();
            pinnedHandle.Dispose();
        }
    }

    private static bool IsSqliteMainDatabase(string path, FileProbe probe)
        => !path.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)
            && probe.MagicPrefix is { } magic
            && magic.AsSpan().StartsWith("SQLite format 3\0"u8);

    private static (string RequestId, Task<ControlMessage> Completion) BeginPinnedRasterOpen(
        RasterHostSupervisor raster,
        string path,
        FileProbe verifiedProbe,
        SafeFileHandle pinnedHandle,
        long pinnedLength,
        uint targetWidth,
        uint targetHeight,
        bool prepareAnimation)
    {
        try
        {
            if (verifiedProbe.Size != pinnedLength)
            {
                throw new InvalidDataException("Pinned RasterHost input did not match its authoritative probe.");
            }
            return raster.BeginPinnedOpen(
                path,
                verifiedProbe,
                pinnedHandle,
                targetWidth,
                targetHeight,
                prepareAnimation);
        }
        finally
        {
            pinnedHandle.Dispose();
        }
    }
}
