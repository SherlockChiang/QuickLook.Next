using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// In-process FFI to quicklook_next_native (the Rust cdylib). The native layer installs the keyboard
/// hook and reads the Explorer selection, then calls back with high-level intent lines, which we decode
/// into <see cref="NativeIntent"/>. (Validated in Spike 3.)
/// </summary>
internal sealed class NativeBridge : IDisposable, IShellNavigation, IPreviewFileProbe
{
    private const string Dll = "quicklook_next_native";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeCallback(IntPtr utf16);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool NativeCancelCallback();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern uint ql_abi_version();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern ulong ql_capabilities();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void ql_set_callback(NativeCallback? cb);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_start();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_stop();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void ql_set_preview_visible(int visible);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void ql_get_selection();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_select_shell_item(
        nint frame, nint view, nint preview, [In] byte[] path, nuint pathLength);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_shell_neighbor(
        nint frame, nint view, nint preview, [In] byte[] path, nuint pathLength, int delta,
        [In] byte[] extensions, nuint extensionsLength, [In, Out] byte[] output, nuint outputCapacity);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_probe_file([In] byte[] pathUtf8, nuint pathLen, [In, Out] byte[] outBuf, nuint outCap);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_probe_file_handle(
            SafeFileHandle sourceHandle,
            ulong expectedLength,
            [In] byte[] logicalNameUtf8,
            nuint logicalNameLen,
            [In, Out] byte[] outBuf,
            nuint outCap,
            out nuint outRequired);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_preview_text([In] byte[] pathUtf8, nuint pathLen, [In, Out] byte[] outBuf, nuint outCap);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_preview_archive([In] byte[] pathUtf8, nuint pathLen, [In, Out] byte[] outBuf, nuint outCap, IntPtr cancelCb);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_preview_ebook([In] byte[] pathUtf8, nuint pathLen, [In, Out] byte[] outBuf, nuint outCap);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_preview_office([In] byte[] pathUtf8, nuint pathLen, [In, Out] byte[] outBuf, nuint outCap, IntPtr cancelCb);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_preview_executable([In] byte[] pathUtf8, nuint pathLen, [In, Out] byte[] outBuf, nuint outCap);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_preview_torrent([In] byte[] pathUtf8, nuint pathLen, [In, Out] byte[] outBuf, nuint outCap);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_preview_folder([In] byte[] pathUtf8, nuint pathLen, [In, Out] byte[] outBuf, nuint outCap, IntPtr cancelCb);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_preview_info(
            [In] byte[] pathUtf8,
            nuint pathLen,
            [In] byte[] kindUtf8,
            nuint kindLen,
            long size,
            long modifiedUnix,
            [In, Out] byte[] outBuf,
            nuint outCap);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_get_thumbnail([In] byte[] pathUtf8, nuint pathLen, int size, [In, Out] byte[] outBuf, nuint outCap);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_get_thumbnail_cancelable([In] byte[] pathUtf8, nuint pathLen, int size, [In, Out] byte[] outBuf, nuint outCap, NativeCancelCallback? cancelCb);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int ql_get_thumbnail_cancelable_with_flags([In] byte[] pathUtf8, nuint pathLen, int size, uint flags, [In, Out] byte[] outBuf, nuint outCap, NativeCancelCallback? cancelCb);
    private delegate int NativePreviewCall(byte[] pathUtf8, nuint pathLen, byte[] outBuf, nuint outCap);
    private delegate int NativePreviewCallWithCancel(byte[] pathUtf8, nuint pathLen, byte[] outBuf, nuint outCap, IntPtr cancelCb);
    private const int MaxNativePreviewJsonBytes = 12 * 1024 * 1024;
    private const int MaxNativeProbeJsonBytes = 512 * 1024;
    private const int MaxNativeRasterBytes = 16 * 1024 * 1024;

    private NativeCallback? _callback; // keep alive: native stores the function pointer
    private Action<NativeIntent>? _onIntent;
    private ulong _capabilities;
    public NativeHookStatus? HookStatus { get; private set; }
    public NativeHookStatus? LastHookFailure { get; private set; }

    public void Start(Action<NativeIntent> onIntent)
    {
        NativeAbi.EnsureCompatible(ql_abi_version());
        _capabilities = ql_capabilities();
        _onIntent = onIntent;
        LastHookFailure = null;
        _callback = OnNative;
        ql_set_callback(_callback);
        int status = ql_start();
        if (status <= 0 || HookStatus?.State == NativeHookState.Failed)
        {
            LastHookFailure = HookStatus?.State == NativeHookState.Failed
                ? HookStatus
                : new NativeHookStatus(NativeHookState.Failed, "START", status);
            Stop();
            throw new InvalidOperationException($"Native keyboard hook failed to start (status {status}).");
        }
        if (HookStatus?.State is not (NativeHookState.Ready or NativeHookState.Degraded))
        {
            Stop();
            throw new InvalidOperationException("Native keyboard hook did not report readiness.");
        }
    }

    public void Stop()
    {
        _onIntent = null;
        try { ql_set_preview_visible(0); } catch { }
        try { ql_stop(); } catch { }
        try { ql_set_callback(null); } catch { }
        _callback = null;
        HookStatus = new NativeHookStatus(NativeHookState.Stopped);
    }

    public void Dispose() => Stop();

    public void SetPreviewVisible(bool visible)
    {
        try { ql_set_preview_visible(visible ? 1 : 0); }
        catch { /* ignore: stale native builds simply behave like the old hook */ }
    }

    public void SyncShellSelection(nint frame, nint view, nint preview, string path)
    {
        if (frame == 0 || view == 0)
            return;
        try
        {
            byte[] encodedPath = Encoding.UTF8.GetBytes(path);
            _ = ql_select_shell_item(frame, view, preview, encodedPath, (nuint)encodedPath.Length);
        }
        catch (EntryPointNotFoundException)
        {
            // Older ABI 3 builds can still preview without synchronizing the Shell selection.
        }
    }

    // Matches the native Shell path bound: 32,767 UTF-16 units at up to 4 UTF-8 bytes each.
    private const int MaxShellPathBytes = 4 * 32_767;

    /// <summary>
    /// Ask the source Shell view for the next item in its display order and select it there.
    /// Blocks for up to the native lookup deadline; call off the UI thread.
    /// </summary>
    public ShellNeighborResult FindShellNeighbor(
        nint frame, nint view, nint preview, string path, int delta, string extensionFilter)
    {
        return preview == 0
            ? ShellNeighborResult.Unavailable
            : LookUpShellNeighbor(frame, view, preview, path, delta, extensionFilter);
    }

    public ShellNeighborResult PeekShellNeighbor(
        nint frame, nint view, string path, int delta, string extensionFilter)
        => LookUpShellNeighbor(frame, view, 0, path, delta, extensionFilter);

    // The native lookup never selects or focuses anything when it gets no preview window.
    private static ShellNeighborResult LookUpShellNeighbor(
        nint frame, nint view, nint preview, string path, int delta, string extensionFilter)
    {
        if (frame == 0 || view == 0)
            return ShellNeighborResult.Unavailable;
        try
        {
            byte[] encodedPath = Encoding.UTF8.GetBytes(path);
            byte[] encodedFilter = Encoding.UTF8.GetBytes(extensionFilter);
            byte[] output = new byte[MaxShellPathBytes];
            int written = ql_shell_neighbor(
                frame, view, preview, encodedPath, (nuint)encodedPath.Length, delta,
                encodedFilter, (nuint)encodedFilter.Length, output, (nuint)output.Length);
            return ShellNeighborResult.FromNative(written, output);
        }
        catch (EntryPointNotFoundException)
        {
            return ShellNeighborResult.Unavailable;
        }
    }

    private void OnNative(IntPtr utf16)
    {
        try
        {
            // Copy the transient native string before returning to the producer thread.
            string? line = Marshal.PtrToStringUni(utf16);
            if (line is null) return;
            NativeHookStatus? hookStatus = NativeHookStatus.TryParse(line);
            if (hookStatus is not null)
            {
                HookStatus = hookStatus;
                if (hookStatus.State == NativeHookState.Failed)
                    LastHookFailure = hookStatus;
                return;
            }
            var intent = NativeIntent.TryParse(line);
            if (intent is not null) _onIntent?.Invoke(intent);
        }
        catch
        {
            // Managed parsing and event handlers must never throw across the native callback ABI.
        }
    }

    /// <summary>Native single-source-of-truth file probe (type/magic/metadata, cached). Null on failure.</summary>
    public FileProbe? ProbeFile(string path)
    {
        try
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            byte[] outBuf = ArrayPool<byte>.Shared.Rent(2048);
            try
            {
                int n = ql_probe_file(pathBytes, (nuint)pathBytes.Length, outBuf, (nuint)outBuf.Length);
                if (n < -2)
                {
                    int required = checked(-n);
                    if (required > MaxNativeProbeJsonBytes)
                        return null;
                    ArrayPool<byte>.Shared.Return(outBuf);
                    outBuf = ArrayPool<byte>.Shared.Rent(required);
                    n = ql_probe_file(pathBytes, (nuint)pathBytes.Length, outBuf, (nuint)outBuf.Length);
                }
                if (n <= 0) return null;

                using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(outBuf, 0, n));
                return ParseProbe(doc.RootElement, path, useNativePath: true);
            }
            finally { ArrayPool<byte>.Shared.Return(outBuf); }
        }
        catch { return null; }
    }

    public bool SupportsHandleProbe => (_capabilities & NativeAbi.HandleProbe) != 0;

    public FileProbe? ProbeFileHandle(SafeFileHandle sourceHandle, long expectedLength, string logicalPath)
    {
        if (!SupportsHandleProbe)
            return null;
        if (expectedLength < 0)
            throw new InvalidDataException("Pinned preview length is invalid.");

        byte[] logicalName = Encoding.UTF8.GetBytes(Path.GetFileName(logicalPath));
        if (logicalName.Length is 0 or > NativeAbi.MaxLogicalNameUtf8Bytes)
            throw new InvalidDataException("Pinned preview logical name is invalid.");

        byte[] outBuf = ArrayPool<byte>.Shared.Rent(2048);
        try
        {
            int status = ql_probe_file_handle(
                sourceHandle,
                checked((ulong)expectedLength),
                logicalName,
                (nuint)logicalName.Length,
                outBuf,
                (nuint)outBuf.Length,
                out nuint required);
            if (status == NativeAbi.StatusBufferTooSmall)
            {
                if (required is 0 || required > MaxNativeProbeJsonBytes)
                    throw new InvalidDataException("Native HANDLE probe output exceeds its bound.");
                ArrayPool<byte>.Shared.Return(outBuf);
                outBuf = ArrayPool<byte>.Shared.Rent(checked((int)required));
                status = ql_probe_file_handle(
                    sourceHandle,
                    checked((ulong)expectedLength),
                    logicalName,
                    (nuint)logicalName.Length,
                    outBuf,
                    (nuint)outBuf.Length,
                    out required);
            }
            if (status != NativeAbi.StatusOk || required is 0 || required > (nuint)outBuf.Length)
                throw new InvalidDataException($"Native HANDLE probe failed with status {status}.");

            return ParseProbe(outBuf, checked((int)required), logicalPath);
        }
        finally { ArrayPool<byte>.Shared.Return(outBuf); }
    }

    private static FileProbe ParseProbe(byte[] utf8Json, int length, string path)
    {
        using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(utf8Json, 0, length));
        return ParseProbe(doc.RootElement, path, useNativePath: false);
    }

    private static FileProbe ParseProbe(JsonElement root, string path, bool useNativePath)
    {
        string magicHex = root.GetProperty("magicHex").GetString() ?? "";
        return new FileProbe(
            useNativePath ? root.GetProperty("path").GetString() ?? path : path,
            root.GetProperty("extension").GetString() ?? "",
            magicHex.Length > 0 ? Convert.FromHexString(magicHex) : [])
        {
            Kind = root.GetProperty("kind").GetString() ?? "unknown",
            Size = root.GetProperty("size").GetInt64(),
            ModifiedUnix = root.GetProperty("modifiedUnix").GetInt64(),
            IsAnimated = root.TryGetProperty("isAnimated", out JsonElement animated)
                && animated.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? animated.GetBoolean()
                    : null,
        };
    }

    public PreviewReady? TryPreview(string requestId, string path, FileProbe probe, CancellationToken cancellationToken = default)
    {
        if (probe.Kind.Equals("certificate", StringComparison.OrdinalIgnoreCase))
            return CertificatePreview.Create(requestId, path, probe.Size);

        NativePreviewCall? call = probe.Kind.ToLowerInvariant() switch
        {
            "text" => ql_preview_text,
            "ebook" => ql_preview_ebook,
            "executable" => ql_preview_executable,
            "torrent" => ql_preview_torrent,
            _ => null,
        };
        NativePreviewCallWithCancel? cancelableCall = probe.Kind.ToLowerInvariant() switch
        {
            "archive" => ql_preview_archive,
            "package" => ql_preview_archive,
            "office" => ql_preview_office,
            "folder" => ql_preview_folder,
            _ => null,
        };

        string? json = cancelableCall is not null
            ? CallPreview(cancelableCall, path, cancellationToken)
            : call is not null
            ? CallPreview(call, path)
            : ShouldUseNativeInfo(probe) ? CallInfoPreview(path, probe) : null;
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var parseTrace = DiagLog.TraceScope("Native", $"preview json parse; bytes={json.Length}", 20);
        return PreviewReadyJson.TryParse(requestId, json, out PreviewReady? ready, out _) ? ready : null;
    }

    public PreviewListing? TryPreviewFolderListing(string path)
    {
        string? json = CallPreview(ql_preview_folder, path, CancellationToken.None);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("listing", out var listing)
                ? JsonSerializer.Deserialize<PreviewListing>(listing.GetRawText(), ProtocolJson.Options)
                : null;
        }
        catch
        {
            return null;
        }
    }

    public NativeRasterImage? TryGetThumbnail(string path, int size)
        => TryGetThumbnail(path, size, CancellationToken.None);

    public NativeRasterImage? TryGetThumbnail(string path, int size, CancellationToken token)
        => TryGetThumbnail(path, size, cacheOnly: false, token);

    public NativeRasterImage? TryGetThumbnail(string path, int size, bool cacheOnly, CancellationToken token)
        => TryGetShellPicture(path, size, cacheOnly ? 1u : 0u, token);

    /// <summary>The icon of a file or its type, in the asked size. No thumbnail handler reads the file.</summary>
    public NativeRasterImage? TryGetIcon(string path, int size, CancellationToken token)
        => TryGetShellPicture(path, size, 2u | 4u, token);

    private static NativeRasterImage? TryGetShellPicture(string path, int size, uint flags, CancellationToken token)
    {
        NativeCancelCallback? cancelCb = null;
        try
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            cancelCb = token.CanBeCanceled
                ? () => token.IsCancellationRequested
                : null;
            return ReadRasterBuffer(cap =>
            {
                byte[] outBuf = ArrayPool<byte>.Shared.Rent(cap);
                try
                {
                    int n = flags != 0
                        ? ql_get_thumbnail_cancelable_with_flags(pathBytes, (nuint)pathBytes.Length, size, flags, outBuf, (nuint)outBuf.Length, cancelCb)
                        : cancelCb is null
                            ? ql_get_thumbnail(pathBytes, (nuint)pathBytes.Length, size, outBuf, (nuint)outBuf.Length)
                            : ql_get_thumbnail_cancelable(pathBytes, (nuint)pathBytes.Length, size, outBuf, (nuint)outBuf.Length, cancelCb);
                    return (n, outBuf);
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(outBuf);
                    throw;
                }
            });
        }
        catch
        {
            return null;
        }
        finally
        {
            GC.KeepAlive(cancelCb);
        }
    }

    private static string? CallPreview(NativePreviewCall call, string path)
    {
        try
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            int cap = 256 * 1024;
            while (cap <= MaxNativePreviewJsonBytes)
            {
                byte[] outBuf = ArrayPool<byte>.Shared.Rent(cap);
                try
                {
                    int n = call(pathBytes, (nuint)pathBytes.Length, outBuf, (nuint)outBuf.Length);
                    if (n > 0)
                        return Encoding.UTF8.GetString(outBuf, 0, n);
                    if (n < 0)
                    {
                        int needed = -n;
                        if (needed <= cap || needed > MaxNativePreviewJsonBytes)
                            return null;
                        cap = needed;
                        continue;
                    }
                    return null;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(outBuf);
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static string? CallPreview(NativePreviewCallWithCancel call, string path, CancellationToken cancellationToken)
    {
        NativeCancelCallback? cancelCb = cancellationToken.CanBeCanceled
            ? () => cancellationToken.IsCancellationRequested
            : null;
        try
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            int cap = 256 * 1024;
            while (cap <= MaxNativePreviewJsonBytes)
            {
                byte[] outBuf = ArrayPool<byte>.Shared.Rent(cap);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IntPtr cancelCbPtr = cancelCb is null
                        ? IntPtr.Zero
                        : Marshal.GetFunctionPointerForDelegate(cancelCb);
                    int n = call(pathBytes, (nuint)pathBytes.Length, outBuf, (nuint)outBuf.Length, cancelCbPtr);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (n > 0)
                        return Encoding.UTF8.GetString(outBuf, 0, n);
                    if (n < 0)
                    {
                        int needed = -n;
                        if (needed <= cap || needed > MaxNativePreviewJsonBytes)
                            return null;
                        cap = needed;
                        continue;
                    }
                    return null;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(outBuf);
                }
            }
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
        finally { GC.KeepAlive(cancelCb); }
    }

    private static NativeRasterImage? ReadRasterBuffer(Func<int, (int Length, byte[] Buffer)> read)
    {
        int cap = 2 * 1024 * 1024;
        while (cap <= MaxNativeRasterBytes)
        {
            var (n, outBuf) = read(cap);
            try
            {
                if (n > 8)
                {
                    int width = BitConverter.ToInt32(outBuf, 0);
                    int height = BitConverter.ToInt32(outBuf, 4);
                    int bytes = checked(width * height * 4);
                    if (width <= 0 || height <= 0 || n < 8 + bytes)
                        return null;
                    byte[] bgra = new byte[bytes];
                    Array.Copy(outBuf, 8, bgra, 0, bytes);
                    return new NativeRasterImage(bgra, width, height);
                }
                if (n < 0)
                {
                    int needed = -n;
                    if (needed <= cap || needed > MaxNativeRasterBytes)
                        return null;
                    cap = needed;
                    continue;
                }
                return null;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(outBuf);
            }
        }

        return null;
    }

    private static bool ShouldUseNativeInfo(FileProbe probe)
        => probe.Kind is "binary" or "unknown" or "disk-image" or "font" or "database" or "mail" or "chm" or "dump" or "elf" or "video" or "audio" or "media";

    private static string? CallInfoPreview(string path, FileProbe probe)
    {
        try
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            byte[] kindBytes = Encoding.UTF8.GetBytes(probe.Kind);
            int cap = 64 * 1024;
            while (cap <= MaxNativePreviewJsonBytes)
            {
                byte[] outBuf = ArrayPool<byte>.Shared.Rent(cap);
                try
                {
                    int n = ql_preview_info(
                        pathBytes,
                        (nuint)pathBytes.Length,
                        kindBytes,
                        (nuint)kindBytes.Length,
                        probe.Size,
                        probe.ModifiedUnix,
                        outBuf,
                        (nuint)outBuf.Length);
                    if (n > 0)
                        return Encoding.UTF8.GetString(outBuf, 0, n);
                    if (n < 0)
                    {
                        int needed = -n;
                        if (needed <= cap || needed > MaxNativePreviewJsonBytes)
                            return null;
                        cap = needed;
                        continue;
                    }
                    return null;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(outBuf);
                }
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

}
