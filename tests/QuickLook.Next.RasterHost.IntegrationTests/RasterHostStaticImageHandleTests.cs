using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;
using Xunit.Abstractions;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class RasterHostStaticImageHandleTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mixed_format_reopens_release_sources_and_ignore_previous_request_close(bool cancelBeforeReceiving)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipeName = $"quicklook_next_raster_mixed_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-mixed-{Guid.NewGuid():N}.bin");
        string logicalStem = Path.Combine(Path.GetTempPath(), $"missing-mixed-{Guid.NewGuid():N}");
        (string Extension, byte[] Bytes)[] corpus =
        [
            ("png", Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEElEQVR42mP4z8DwH4QZGBgAAL8BA/2t7mQAAAAASUVORK5CYII=")),
            ("ico", await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "static.ico"), timeout.Token)),
            ("jpg", await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "static.jpg"), timeout.Token)),
            ("jpg", await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cmyk.jpg"), timeout.Token)),
            ("bmp", CreateOnePixelBmp()),
        ];
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        bool hostExited = false;
        var latencySamples = new List<MixedPreviewLatencySample>();
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));
            string? previousRequestId = null;
            for (int round = 0; round < 3; round++)
            {
                foreach (var sample in corpus)
                {
                    await File.WriteAllBytesAsync(physicalPath, sample.Bytes, timeout.Token);
                    string logicalPath = logicalStem + "." + sample.Extension;
                    Assert.False(File.Exists(logicalPath));
                    string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                    string? canceledRequestId = cancelBeforeReceiving
                        ? RandomNumberGenerator.GetHexString(32).ToLowerInvariant()
                        : null;
                    long? cancelSentTimestamp = null;
                    var openToComplete = Stopwatch.StartNew();
                    // Keep reading while the opens and closes are sent, as RasterHostSupervisor does.
                    // A close waits for the publish gate, which the host holds while it sends output.
                    Task received = ReceiveStaticImagePreviewAsync(channel, host, requestId, timeout.Token, canceledRequestId);
                    var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
                    try
                    {
                        var probe = new FileProbe(logicalPath, "." + sample.Extension,
                            sample.Bytes[..Math.Min(sample.Bytes.Length, 64)])
                        {
                            Kind = "image",
                            Size = pinned.Length,
                        };
                        if (canceledRequestId is not null)
                        {
                            long canceledHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                            await channel.SendAsync(new PreviewOpenHandle(
                                canceledRequestId, canceledHandle, pinned.Length, logicalPath, probe)
                            {
                                TargetWidth = 64,
                                TargetHeight = 64,
                            }, timeout.Token);
                            // Cancel without awaiting any preview output, then reopen the same
                            // exact file object with a distinct request and receiver-owned HANDLE.
                            await channel.SendAsync(new PreviewClose(canceledRequestId), timeout.Token);
                            cancelSentTimestamp = Stopwatch.GetTimestamp();
                        }
                        long handle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                        await channel.SendAsync(new PreviewOpenHandle(
                            requestId, handle, pinned.Length, logicalPath, probe)
                        {
                            TargetWidth = 64,
                            TargetHeight = 64,
                        }, timeout.Token);
                    }
                    finally
                    {
                        pinned.Handle.Dispose();
                    }

                    // Pipe ordering places this stale close after the new open.
                    if (previousRequestId is not null)
                        await channel.SendAsync(new PreviewClose(previousRequestId), timeout.Token);
                    await received;
                    openToComplete.Stop();
                    Assert.False(TryOverwriteFile(physicalPath));
                    double? cancelToReadyMs = cancelSentTimestamp is long cancelTimestamp
                        ? Stopwatch.GetElapsedTime(cancelTimestamp).TotalMilliseconds
                        : null;
                    await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
                    var closeToWritable = Stopwatch.StartNew();
                    await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
                    closeToWritable.Stop();
                    latencySamples.Add(new MixedPreviewLatencySample(
                        sample.Extension,
                        round,
                        cancelBeforeReceiving,
                        openToComplete.Elapsed.TotalMilliseconds,
                        cancelToReadyMs,
                        closeToWritable.Elapsed.TotalMilliseconds));
                    Assert.False(host.HasExited);
                    previousRequestId = requestId;
                }
            }
        }
        finally
        {
            try { hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host); }
            finally { try { File.Delete(physicalPath); } catch { } }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
        WriteMixedPreviewLatencyReport(latencySamples, cancelBeforeReceiving);
    }

    [Fact]
    public async Task Prefetch_replies_once_and_leaves_the_active_preview_and_sources_alone()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipeName = $"quicklook_next_raster_prefetch_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        string stem = Path.Combine(Path.GetTempPath(), $"quicklook-next-prefetch-{Guid.NewGuid():N}");
        string current = stem + "-1.bmp", next = stem + "-2.bmp", broken = stem + "-3.png", vector = stem + "-4.svg";
        await File.WriteAllBytesAsync(current, CreateOnePixelBmp(), timeout.Token);
        await File.WriteAllBytesAsync(next, CreateGradientBmp(64, 48), timeout.Token);
        await File.WriteAllBytesAsync(broken, "not an image"u8.ToArray(), timeout.Token);
        await File.WriteAllTextAsync(vector, "<svg xmlns='http://www.w3.org/2000/svg' width='4' height='4'/>", timeout.Token);
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        bool hostExited = false;
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            var ready = Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.True(ready.ImagePrefetchSupported);
            Assert.True(ready.NeighborThumbnailSupported);

            string currentId = await OpenAsync(current);
            await ReceiveStaticImagePreviewAsync(channel, host, currentId, timeout.Token);
            // Nothing but the reply may arrive: a prefetch has no surface and no preview error.
            Assert.True(await PrefetchAsync(next));
            Assert.True(await PrefetchAsync(next));
            Assert.False(await PrefetchAsync(broken));
            Assert.False(await PrefetchAsync(vector));
            Assert.False(await PrefetchAsync(next, lengthError: 1));
            Assert.False(await PrefetchAsync(next, targetWidth: 100_000));

            PreviewImageThumbnail? thumbnail = await MakeThumbnailAsync(current);
            Assert.True(thumbnail?.HasValidPixels());
            Assert.Equal(thumbnail!.Bgra, (await MakeThumbnailAsync(current))!.Bgra);
            Assert.Null(await MakeThumbnailAsync(broken));
            Assert.Null(await MakeThumbnailAsync(vector));
            Assert.Null(await MakeThumbnailAsync(next, lengthError: 1));
            PreviewImageThumbnail neighbor = Assert.IsType<PreviewImageThumbnail>(await MakeThumbnailAsync(next));
            Assert.Equal((64, 48), (neighbor.Width, neighbor.Height));
            // A file grid asks for a larger picture, and for the size alone if Windows has a picture.
            PreviewNeighborThumbnailReady tile = await AskAsync(next, PreviewImageThumbnail.TileEdge);
            Assert.True(tile.Thumbnail?.HasValidPixels(PreviewImageThumbnail.TileEdge));
            Assert.Equal((64, 48), (tile.SourceWidth, tile.SourceHeight));
            PreviewNeighborThumbnailReady size = await AskAsync(next, 0);
            Assert.Null(size.Thumbnail);
            Assert.Equal((64, 48), (size.SourceWidth, size.SourceHeight));
            foreach (var (path, edge) in new[] { (broken, 0), (vector, 0), (next, -1), (next, 8), (next, PreviewImageThumbnail.TileEdge + 1) })
            {
                PreviewNeighborThumbnailReady nothing = await AskAsync(path, edge);
                Assert.Null(nothing.Thumbnail);
                Assert.Equal(0, nothing.SourceWidth);
            }
            await WaitUntilAsync(() => TryOverwriteFile(broken), timeout.Token);

            await channel.SendAsync(new PreviewClose(currentId), timeout.Token);
            string nextId = await OpenAsync(next);
            await ReceiveStaticImagePreviewAsync(channel, host, nextId, timeout.Token);
            await channel.SendAsync(new PreviewClose(nextId), timeout.Token);
            // Kept pixels must not keep the file open.
            await WaitUntilAsync(() => TryOverwriteFile(next), timeout.Token);
            Assert.False(host.HasExited);

            async Task<string> OpenAsync(string path)
            {
                string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                var source = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
                using (source.Handle)
                {
                    await channel.SendAsync(new PreviewOpenHandle(
                        requestId, WindowsHandleTransfer.DuplicateFileToProcess(source.Handle, host.SafeHandle),
                        source.Length, path, Probe(path, source.Length))
                    {
                        TargetWidth = 64,
                        TargetHeight = 64,
                    }, timeout.Token);
                }
                return requestId;
            }

            async Task<bool> PrefetchAsync(string path, long lengthError = 0, uint targetWidth = 64)
            {
                string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                var source = WindowsHandleTransfer.OpenReadOnlyFile(path);
                using (source.Handle)
                {
                    await channel.SendAsync(new PreviewImagePrefetch(
                        requestId, WindowsHandleTransfer.DuplicateFileToProcess(source.Handle, host.SafeHandle),
                        source.Length + lengthError, path, Probe(path, source.Length))
                    {
                        TargetWidth = targetWidth,
                        TargetHeight = 64,
                    }, timeout.Token);
                }
                var reply = Assert.IsType<PreviewImagePrefetchReady>(await channel.ReceiveAsync(timeout.Token));
                Assert.Equal(requestId, reply.RequestId);
                return reply.Decoded;
            }

            async Task<PreviewImageThumbnail?> MakeThumbnailAsync(string path, long lengthError = 0)
                => (await AskAsync(path, PreviewImageThumbnail.MaxEdge, lengthError)).Thumbnail;

            async Task<PreviewNeighborThumbnailReady> AskAsync(string path, int edge, long lengthError = 0)
            {
                string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                var source = WindowsHandleTransfer.OpenReadOnlyFile(path);
                using (source.Handle)
                {
                    long remote = WindowsHandleTransfer.DuplicateFileToProcess(source.Handle, host.SafeHandle);
                    var request = new PreviewNeighborThumbnail(
                        requestId, remote, source.Length + lengthError, path, Probe(path, source.Length))
                    {
                        Edge = edge,
                    };
                    await channel.SendAsync(request, timeout.Token);
                }
                var reply = Assert.IsType<PreviewNeighborThumbnailReady>(await channel.ReceiveAsync(timeout.Token));
                Assert.Equal(requestId, reply.RequestId);
                return reply;
            }

            static FileProbe Probe(string path, long length)
                => new(path, Path.GetExtension(path), []) { Kind = "image", Size = length };
        }
        finally
        {
            try { hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host); }
            finally
            {
                foreach (string path in new[] { current, next, broken, vector })
                    try { File.Delete(path); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Fact]
    public async Task Repeated_system_codec_previews_return_resources_after_idle_trim()
    {
        const int warmupCycleCount = 8;
        const int measuredCycleCount = 24;
        const int handleRecoveryBudget = 16;
        const long privateByteRecoveryBudget = 32L * 1024 * 1024;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipeName = $"quicklook_next_raster_wic_cycle_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        var startInfo = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        };
        startInfo.Environment["QL_IDLE_TRIM_SECONDS"] = "1";
        startInfo.Environment["QL_IDLE_TRIM_CHECK_MILLISECONDS"] = "100";
        using Process host = Process.Start(startInfo) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-wic-cycle-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-wic-cycle-{Guid.NewGuid():N}.png");
        byte[] image = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEElEQVR42mP4z8DwH4QZGBgAAL8BA/2t7mQAAAAASUVORK5CYII=");
        bool hostExited = false;

        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            int baselineHandles = 0;
            int lowestHandles = 0;
            int peakHandles = 0;
            long baselinePrivateBytes = 0;
            long peakPrivateBytes = 0;
            for (int cycle = 0; cycle <= warmupCycleCount + measuredCycleCount; cycle++)
            {
                await File.WriteAllBytesAsync(physicalPath, image, timeout.Token);
                string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
                long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                var probe = new FileProbe(logicalPath, ".png", image[..8])
                {
                    Kind = "image",
                    Size = pinned.Length,
                };
                await channel.SendAsync(new PreviewOpenHandle(
                    requestId,
                    hostHandle,
                    pinned.Length,
                    logicalPath,
                    probe)
                {
                    TargetWidth = 64,
                    TargetHeight = 64,
                }, timeout.Token);
                pinned.Handle.Dispose();

                PreviewSurface? surface = null;
                PreviewReady? ready = null;
                PreviewImageWaveform? waveform = null;
                while (surface is null || ready is null || waveform is null)
                {
                    ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                        ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed during system-codec cycle preview");
                    if (message is PreviewError error)
                        throw new Xunit.Sdk.XunitException(error.Message);
                    if (message is PreviewSurface receivedSurface)
                    {
                        surface = receivedSurface;
                        using var localSurfaceHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(
                            WindowsHandleTransfer.DuplicateHandleFromProcess(host.SafeHandle, surface.SharedHandle),
                            ownsHandle: true);
                        Assert.False(localSurfaceHandle.IsInvalid);
                        await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                    }
                    ready = message as PreviewReady ?? ready;
                    waveform = message as PreviewImageWaveform ?? waveform;
                }

                await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
                await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
                host.Refresh();
                if (cycle == warmupCycleCount)
                {
                    baselineHandles = lowestHandles = host.HandleCount;
                    baselinePrivateBytes = host.PrivateMemorySize64;
                }
                else if (cycle > warmupCycleCount)
                {
                    lowestHandles = Math.Min(lowestHandles, host.HandleCount);
                    peakHandles = Math.Max(peakHandles, host.HandleCount);
                    peakPrivateBytes = Math.Max(peakPrivateBytes, host.PrivateMemorySize64);
                }
            }

            // Each preview leaves about 11 handles to the garbage collector, which returns some 100 at a
            // time. The baseline can be anywhere between two collections, even near the peak, so what the
            // previews left behind is measured from the lowest count.
            Assert.True(peakHandles > lowestHandles + handleRecoveryBudget);
            Assert.True(peakPrivateBytes >= baselinePrivateBytes);
            await WaitUntilAsync(() =>
            {
                host.Refresh();
                return host.HandleCount <= baselineHandles + handleRecoveryBudget
                    // A baseline near the peak would accept a host that returns nothing.
                    && host.HandleCount < peakHandles - handleRecoveryBudget
                    && host.PrivateMemorySize64 <= baselinePrivateBytes + privateByteRecoveryBudget;
            }, timeout.Token);
            Assert.False(File.Exists(logicalPath));
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Fact]
    public async Task Repeated_image_handle_previews_release_sources_without_linear_handle_growth()
    {
        // Hosted .NET/D3D stacks can continue creating bounded worker/runtime handles after the
        // first few previews. Warm through that startup ramp before measuring the 32-cycle slope;
        // a per-preview leak still exceeds the unchanged budget during the measured window.
        const int warmupCycleCount = 64;
        const int baselineWindowCycleCount = 8;
        const int measuredCycleCount = 32;
        const int handleGrowthBudget = 12;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipeName = $"quicklook_next_raster_cycle_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-cycle-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-cycle-{Guid.NewGuid():N}.ico");
        byte[] image = await File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "static.ico"),
            timeout.Token);
        bool hostExited = false;

        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            int baselinePeakHandles = 0;
            int peakHandles = 0;
            int lastMeasuredHandles = 0;
            // Thread counts are diagnostics only: each runtime thread owns handles, so they show
            // whether a budget failure follows thread growth or a per-preview resource.
            int baselinePeakThreads = 0;
            int peakThreads = 0;
            int lastMeasuredThreads = 0;
            // E26-04: separate maxima need not refer to the same cycle. Keep the original
            // samples paired and defer formatting until after both windows are complete.
            var samples = new List<(int Cycle, long Ms, int Handles, int Threads)>(
                baselineWindowCycleCount + measuredCycleCount);
            var elapsed = Stopwatch.StartNew();
            for (int cycle = 0; cycle <= warmupCycleCount + measuredCycleCount; cycle++)
            {
                await File.WriteAllBytesAsync(physicalPath, image, timeout.Token);
                string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
                long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                var probe = new FileProbe(logicalPath, ".ico", image[..Math.Min(16, image.Length)])
                {
                    Kind = "image",
                    Size = pinned.Length,
                };
                await channel.SendAsync(new PreviewOpenHandle(
                    requestId,
                    hostHandle,
                    pinned.Length,
                    logicalPath,
                    probe)
                {
                    TargetWidth = 64,
                    TargetHeight = 64,
                }, timeout.Token);
                pinned.Handle.Dispose();

                PreviewSurface? surface = null;
                PreviewReady? ready = null;
                PreviewImageWaveform? waveform = null;
                while (surface is null || ready is null || waveform is null)
                {
                    ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                        ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed during cycle preview");
                    if (message is PreviewError error)
                        throw new Xunit.Sdk.XunitException(error.Message);
                    if (message is PreviewSurface receivedSurface)
                    {
                        surface = receivedSurface;
                        using var localSurfaceHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(
                            WindowsHandleTransfer.DuplicateHandleFromProcess(host.SafeHandle, surface.SharedHandle),
                            ownsHandle: true);
                        Assert.False(localSurfaceHandle.IsInvalid);
                        await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                    }
                    ready = message as PreviewReady ?? ready;
                    waveform = message as PreviewImageWaveform ?? waveform;
                }

                await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
                await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
                host.Refresh();
                int handleCount = host.HandleCount;
                int threadCount = host.Threads.Count;
                if (cycle <= warmupCycleCount - baselineWindowCycleCount)
                    continue;

                samples.Add((cycle, elapsed.ElapsedMilliseconds, handleCount, threadCount));
                if (cycle <= warmupCycleCount)
                {
                    baselinePeakHandles = Math.Max(baselinePeakHandles, handleCount);
                    baselinePeakThreads = Math.Max(baselinePeakThreads, threadCount);
                }
                else
                {
                    peakHandles = Math.Max(peakHandles, handleCount);
                    lastMeasuredHandles = handleCount;
                    peakThreads = Math.Max(peakThreads, threadCount);
                    lastMeasuredThreads = threadCount;
                }
            }

            Assert.Equal(baselineWindowCycleCount + measuredCycleCount, samples.Count);
            output.WriteLine($"E26-04 cycle@ms=handles/threads (baseline ends at {warmupCycleCount}): " +
                string.Join(" ", samples.Select(s => $"{s.Cycle}@{s.Ms}={s.Handles}/{s.Threads}")));
            Assert.True(baselinePeakHandles > 0, "The warmup handle-count window was not sampled.");
            Assert.True(
                peakHandles <= baselinePeakHandles + handleGrowthBudget,
                $"RasterHost handle growth exceeded the bounded budget: warmupPeak={baselinePeakHandles}, " +
                $"measuredPeak={peakHandles}, measuredLast={lastMeasuredHandles}, budget={handleGrowthBudget}; " +
                $"threads warmupPeak={baselinePeakThreads}, measuredPeak={peakThreads}, " +
                $"measuredLast={lastMeasuredThreads}.");
            Assert.False(File.Exists(logicalPath));
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Theory]
    [InlineData("ico")]
    [InlineData("png")]
    [InlineData("jpg")]
    public async Task Image_handle_decodes_without_an_input_anchor_or_logical_path(string format)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string pipeName = $"quicklook_next_raster_{format}_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.{format}");
        bool hostExited = false;

        try
        {
            if (format == "ico")
                File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "static.ico"), physicalPath);
            else if (format == "jpg")
                File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "static.jpg"), physicalPath);
            else
                await File.WriteAllBytesAsync(physicalPath, Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEElEQVR42mP4z8DwH4QZGBgAAL8BA/2t7mQAAAAASUVORK5CYII="), timeout.Token);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            string extension = "." + format;
            byte[] magic = format switch
            {
                "ico" => [0, 0, 1, 0],
                "jpg" => [0xFF, 0xD8, 0xFF],
                _ => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
            };
            var probe = new FileProbe(logicalPath, extension, magic)
            {
                Kind = "image",
                Size = pinned.Length,
            };
            await channel.SendAsync(new PreviewOpenHandle(
                requestId,
                hostHandle,
                pinned.Length,
                logicalPath,
                probe)
            {
                TargetWidth = 64,
                TargetHeight = 64,
            }, timeout.Token);
            pinned.Handle.Dispose();

            PreviewSurface? surface = null;
            PreviewReady? ready = null;
            PreviewImageWaveform? waveform = null;
            var messageOrder = new List<Type>();
            while (surface is null || ready is null || waveform is null)
            {
                ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                    ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before completing the image preview");
                messageOrder.Add(message.GetType());
                if (message is PreviewError error)
                    throw new Xunit.Sdk.XunitException(error.Message);
                if (message is PreviewSurface receivedSurface)
                {
                    surface = receivedSurface;
                    using var localSurfaceHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(
                        WindowsHandleTransfer.DuplicateHandleFromProcess(host.SafeHandle, surface.SharedHandle),
                        ownsHandle: true);
                    Assert.False(localSurfaceHandle.IsInvalid);
                    await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                }
                ready = message as PreviewReady ?? ready;
                waveform = message as PreviewImageWaveform ?? waveform;
            }

            Assert.Equal("image", ready.Kind);
            Assert.True(surface.Width > 0 && surface.Height > 0);
            Assert.Equal(requestId, waveform.RequestId);
            Assert.True(ImageWaveformBuilder.IsValid(waveform.Waveform));
            Assert.Equal(
                ImageWaveformBuilder.ScopeWidth * ImageWaveformBuilder.ScopeHeight * 3,
                waveform.Waveform.RgbDensity.Length);
            Assert.True(
                messageOrder.IndexOf(typeof(PreviewSurface))
                    < messageOrder.IndexOf(typeof(PreviewImageWaveform)));
            Assert.True(
                messageOrder.IndexOf(typeof(PreviewReady))
                    < messageOrder.IndexOf(typeof(PreviewImageWaveform)));
            string inputDirectory = Path.Combine(
                Path.GetTempPath(),
                "QuickLookNext",
                "raster-inputs",
                host.Id.ToString(),
                "input-" + requestId);
            Assert.False(Directory.Exists(inputDirectory));
            Assert.False(TryOverwriteFile(physicalPath));
            await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Fact]
    public async Task Zoom_refresh_decodes_a_long_image_past_the_window_box_within_the_pixel_budget()
    {
        const int SourceWidth = 200;
        const int SourceHeight = 9000;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string pipeName = $"quicklook_next_raster_long_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-long-{Guid.NewGuid():N}.bmp");
        bool hostExited = false;

        try
        {
            await File.WriteAllBytesAsync(physicalPath, CreateGradientBmp(SourceWidth, SourceHeight), timeout.Token);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(physicalPath, ".bmp", [(byte)'B', (byte)'M'])
            {
                Kind = "image",
                Size = pinned.Length,
            };
            // A window-sized box turns the tall image into a thin strip.
            await channel.SendAsync(new PreviewOpenHandle(requestId, hostHandle, pinned.Length, physicalPath, probe)
            {
                TargetWidth = 640,
                TargetHeight = 480,
            }, timeout.Token);
            pinned.Handle.Dispose();

            PreviewSurface? initial = null;
            PreviewReady? ready = null;
            bool thumbnail = false;
            bool waveform = false;
            while (initial is null || ready is null)
            {
                ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                    ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before the long image preview");
                if (message is PreviewError error)
                    throw new Xunit.Sdk.XunitException(error.Message);
                if (message is PreviewSurface surface)
                {
                    initial = surface;
                    await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                }
                ready = message as PreviewReady ?? ready;
                thumbnail |= message is PreviewImageThumbnail;
                waveform |= message is PreviewImageWaveform;
            }
            Assert.Equal((SourceWidth, SourceHeight), (ready.SourceWidth, ready.SourceHeight));
            Assert.True(initial.Height <= 480 && initial.Width < 20, $"{initial.Width}x{initial.Height}");

            (int expectedWidth, int expectedHeight) = PreviewRasterBudget.Fit(
                SourceWidth, SourceHeight, PreviewRasterBudget.MaxEdge, PreviewRasterBudget.MaxEdge);
            await channel.SendAsync(new PreviewImageRefresh(requestId, 1, HdrDisplayEnabled: false)
            {
                TargetWidth = (uint)expectedWidth,
                TargetHeight = (uint)expectedHeight,
            }, timeout.Token);

            // Drain the parent's sidecars too: a host blocked sending one would hold the publish
            // gate that the final close needs.
            PreviewSurface? refreshed = null;
            while (refreshed is null || !thumbnail || !waveform)
            {
                ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                    ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before the zoom refresh");
                if (message is PreviewImageRefreshError)
                    throw new Xunit.Sdk.XunitException("zoom refresh was rejected");
                thumbnail |= message is PreviewImageThumbnail;
                waveform |= message is PreviewImageWaveform;
                if (message is PreviewSurface surface)
                {
                    await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                    if (surface.ImageGeneration == 1)
                        refreshed = surface;
                }
            }

            // The long edge passes the old 2048 cap while the pixel budget still holds. The host fits
            // the source into the requested box, so rounding can trim a pixel or two.
            Assert.InRange(refreshed.Width, (uint)expectedWidth - 2, (uint)expectedWidth);
            Assert.InRange(refreshed.Height, (uint)expectedHeight - 2, (uint)expectedHeight);
            Assert.True(refreshed.Height > 2048);
            Assert.True(PreviewRasterBudget.IsValid((int)refreshed.Width, (int)refreshed.Height));

            await channel.SendAsync(new PreviewImageRefreshClose(requestId, 1), timeout.Token);
            await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Fact]
    public async Task Image_metadata_child_keeps_an_independent_handle_lease_after_parent_close()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string pipeName = $"quicklook_next_raster_metadata_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-metadata-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-metadata-{Guid.NewGuid():N}.png");
        byte[] image = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEElEQVR42mP4z8DwH4QZGBgAAL8BA/2t7mQAAAAASUVORK5CYII=");
        bool hostExited = false;

        try
        {
            await File.WriteAllBytesAsync(physicalPath, image, timeout.Token);
            Assert.False(File.Exists(logicalPath));
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            string parentRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            try
            {
                long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                var probe = new FileProbe(
                    logicalPath,
                    ".png",
                    [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
                {
                    Kind = "image",
                    Size = pinned.Length,
                };
                await channel.SendAsync(new PreviewOpenHandle(
                    parentRequestId,
                    hostHandle,
                    pinned.Length,
                    logicalPath,
                    probe)
                {
                    TargetWidth = 64,
                    TargetHeight = 64,
                }, timeout.Token);
            }
            finally
            {
                pinned.Handle.Dispose();
            }

            await ReceiveStaticImagePreviewAsync(
                channel,
                host,
                parentRequestId,
                timeout.Token);
            Assert.False(TryOverwriteFile(physicalPath));

            string metadataRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            await channel.SendAsync(
                new PreviewImageMetadataOpen(metadataRequestId, parentRequestId),
                timeout.Token);
            // The metadata-open message is ordered before this close on the same pipe. RasterHost
            // must therefore acquire a child lease before releasing the retained parent source.
            await channel.SendAsync(new PreviewClose(parentRequestId), timeout.Token);

            PreviewImageMetadataReady? metadataReady = null;
            while (metadataReady is null)
            {
                ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                    ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before returning HANDLE image metadata.");
                if (message is PreviewError error && error.RequestId == metadataRequestId)
                    throw new Xunit.Sdk.XunitException(error.Message);
                if (message is PreviewImageMetadataReady ready
                    && ready.RequestId == metadataRequestId)
                {
                    metadataReady = ready;
                }
                else if (message is PreviewSurface surface)
                {
                    await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                }
            }

            Assert.Equal(parentRequestId, metadataReady.PreviewRequestId);
            Assert.Equal("PNG", metadataReady.Metadata.Format);
            Assert.Equal((uint)2, metadataReady.Metadata.Width);
            Assert.Equal((uint)1, metadataReady.Metadata.Height);

            await channel.SendAsync(
                new PreviewImageMetadataClose(metadataRequestId),
                timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
            Assert.False(File.Exists(logicalPath));
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Fact]
    public async Task Windows_metadata_supplement_reads_bmp_from_the_retained_handle_after_parent_close()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string pipeName = $"quicklook_next_raster_wic_metadata_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-wic-metadata-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-wic-metadata-{Guid.NewGuid():N}.bmp");
        byte[] image = CreateOnePixelBmp();
        bool hostExited = false;

        try
        {
            await File.WriteAllBytesAsync(physicalPath, image, timeout.Token);
            Assert.False(File.Exists(logicalPath));
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            string parentRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            try
            {
                long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                    pinned.Handle,
                    host.SafeHandle);
                var probe = new FileProbe(logicalPath, ".bmp", image[..16])
                {
                    Kind = "image",
                    Size = pinned.Length,
                };
                await channel.SendAsync(new PreviewOpenHandle(
                    parentRequestId,
                    hostHandle,
                    pinned.Length,
                    logicalPath,
                    probe)
                {
                    TargetWidth = 64,
                    TargetHeight = 64,
                }, timeout.Token);
            }
            finally
            {
                pinned.Handle.Dispose();
            }

            await ReceiveStaticImagePreviewAsync(channel, host, parentRequestId, timeout.Token);
            Assert.False(TryOverwriteFile(physicalPath));

            string metadataRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            await channel.SendAsync(
                new PreviewImageMetadataOpen(metadataRequestId, parentRequestId),
                timeout.Token);
            await channel.SendAsync(new PreviewClose(parentRequestId), timeout.Token);

            PreviewImageMetadataReady? metadataReady = null;
            while (metadataReady is null)
            {
                ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                    ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before returning WIC HANDLE image metadata.");
                if (message is PreviewError error && error.RequestId == metadataRequestId)
                    throw new Xunit.Sdk.XunitException(error.Message);
                if (message is PreviewImageMetadataReady ready
                    && ready.RequestId == metadataRequestId)
                {
                    metadataReady = ready;
                }
                else if (message is PreviewSurface surface)
                {
                    await channel.SendAsync(
                        new PreviewSurfaceRelease(surface.TransferId),
                        timeout.Token);
                }
            }

            Assert.Equal(parentRequestId, metadataReady.PreviewRequestId);
            Assert.Equal("BMP", metadataReady.Metadata.Format);
            Assert.Equal((uint)1, metadataReady.Metadata.Width);
            Assert.Equal((uint)1, metadataReady.Metadata.Height);
            Assert.InRange(
                metadataReady.Metadata.HorizontalResolution ?? 0,
                95.9,
                96.1);
            Assert.InRange(
                metadataReady.Metadata.VerticalResolution ?? 0,
                95.9,
                96.1);

            await channel.SendAsync(
                new PreviewImageMetadataClose(metadataRequestId),
                timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
            Assert.False(File.Exists(logicalPath));
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Fact]
    public async Task Windows_property_handler_reads_a_missing_logical_image_from_the_retained_handle()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string physicalPath = Path.Combine(
            Path.GetTempPath(),
            $"quicklook-next-property-handler-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(
            Path.GetTempPath(),
            $"missing-property-handler-{Guid.NewGuid():N}.bmp");
        byte[] image = CreateOnePixelBmp();

        try
        {
            await File.WriteAllBytesAsync(physicalPath, image, timeout.Token);
            Assert.False(File.Exists(logicalPath));
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            try
            {
                ImageMetadata? metadata =
                    await WindowsPropertyHandlerMetadataReader.TryReadHandleAsync(
                        pinned.Handle,
                        pinned.Length,
                        Path.GetFileName(logicalPath),
                        TimeSpan.FromSeconds(5),
                        timeout.Token);

                Assert.NotNull(metadata);
                Assert.Equal((uint)1, metadata.Width);
                Assert.Equal((uint)1, metadata.Height);
                Assert.InRange(metadata.HorizontalResolution ?? 0, 95.9, 96.1);
                Assert.InRange(metadata.VerticalResolution ?? 0, 95.9, 96.1);
            }
            finally
            {
                pinned.Handle.Dispose();
            }
            Assert.False(File.Exists(logicalPath));
        }
        finally
        {
            try { File.Delete(physicalPath); } catch { }
        }
    }

    [Fact]
    public void Windows_property_handler_stream_uses_raw_pointer_read_write_abi()
    {
        Type streamInterface = typeof(WindowsPropertyHandlerMetadataReader.IRawComStream);
        Assert.Equal(
            new Guid("0000000C-0000-0000-C000-000000000046"),
            streamInterface.GUID);

        var read = streamInterface.GetMethod(
            nameof(WindowsPropertyHandlerMetadataReader.IRawComStream.Read));
        Assert.NotNull(read);
        Assert.Equal(typeof(int), read.ReturnType);
        Assert.Equal(
            [typeof(nint), typeof(uint), typeof(nint)],
            read.GetParameters().Select(static parameter => parameter.ParameterType));

        var write = streamInterface.GetMethod(
            nameof(WindowsPropertyHandlerMetadataReader.IRawComStream.Write));
        Assert.NotNull(write);
        Assert.Equal(typeof(int), write.ReturnType);
        Assert.Equal(
            [typeof(nint), typeof(uint), typeof(nint)],
            write.GetParameters().Select(static parameter => parameter.ParameterType));
        Assert.DoesNotContain(
            streamInterface.GetMethods().SelectMany(static method => method.GetParameters()),
            static parameter => parameter.ParameterType == typeof(byte[]));
    }

    [Fact]
    public void Windows_property_handler_stream_rejects_oversized_read_before_touching_source()
    {
        byte[] sourceBytes = [1, 2, 3, 4];
        using var source = new MemoryStream(sourceBytes, writable: false);
        using var stream = new WindowsPropertyHandlerMetadataReader.ReadOnlyComStream(
            source,
            source.Length,
            CancellationToken.None);
        nint buffer = Marshal.AllocHGlobal(sourceBytes.Length);
        nint bytesRead = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            Marshal.WriteInt32(bytesRead, -1);
            int oversized = stream.Read(
                buffer,
                WindowsPropertyHandlerMetadataReader.ReadOnlyComStream.MaxSingleReadBytes + 1,
                bytesRead);

            Assert.Equal(unchecked((int)0x80030009), oversized);
            Assert.Equal(0, Marshal.ReadInt32(bytesRead));
            Assert.Equal(0, source.Position);

            int success = stream.Read(buffer, (uint)sourceBytes.Length, bytesRead);
            Assert.Equal(0, success);
            Assert.Equal(sourceBytes.Length, Marshal.ReadInt32(bytesRead));
            Assert.Equal(sourceBytes.Length, source.Position);
            byte[] copied = new byte[sourceBytes.Length];
            Marshal.Copy(buffer, copied, 0, copied.Length);
            Assert.Equal(sourceBytes, copied);
        }
        finally
        {
            Marshal.FreeHGlobal(bytesRead);
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    public async Task System_metadata_drain_watchdog_has_a_hard_grace_bound()
    {
        var pending = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var stopwatch = Stopwatch.StartNew();

        bool drained = await SystemImageMetadataReader.DrainsWithinGraceAsync(
            pending.Task,
            TimeSpan.FromMilliseconds(50));

        stopwatch.Stop();
        Assert.False(drained);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(2));
        pending.TrySetResult();
        Assert.True(await SystemImageMetadataReader.DrainsWithinGraceAsync(
            pending.Task,
            TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Image_metadata_merge_precedence_is_native_then_property_handler_then_wic()
    {
        var native = new ImageMetadata
        {
            Format = "PNG",
            Title = "native",
            Width = 10,
            HdrTransferFunction = "PQ",
        };
        var propertyHandler = new ImageMetadata
        {
            Format = "Property",
            Title = "property",
            Width = 20,
            Height = 21,
            VerticalResolution = 72,
            HdrColorPrimaries = "BT.2020",
        };
        var wic = new ImageMetadata
        {
            Format = "WIC",
            Width = 30,
            Height = 31,
            HorizontalResolution = 96,
            VerticalResolution = 97,
            HdrMetadataComplete = true,
        };

        ImageMetadata? merged = SystemImageMetadataReader.Merge(
            WindowsPropertyHandlerMetadataReader.Merge(native, propertyHandler),
            wic);

        Assert.NotNull(merged);
        Assert.Equal("PNG", merged.Format);
        Assert.Equal("native", merged.Title);
        Assert.Equal((uint)10, merged.Width);
        Assert.Equal((uint)21, merged.Height);
        Assert.Equal(96, merged.HorizontalResolution);
        Assert.Equal(72, merged.VerticalResolution);
        Assert.Equal("PQ", merged.HdrTransferFunction);
        Assert.Equal("BT.2020", merged.HdrColorPrimaries);
        Assert.True(merged.HdrMetadataComplete);
    }

    [Fact]
    public async Task Image_metadata_child_with_missing_parent_fails_closed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string pipeName = $"quicklook_next_raster_metadata_missing_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        bool hostExited = false;

        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            string metadataRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            string missingParentRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            await channel.SendAsync(
                new PreviewImageMetadataOpen(metadataRequestId, missingParentRequestId),
                timeout.Token);

            var error = Assert.IsType<PreviewError>(
                await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(metadataRequestId, error.RequestId);
            Assert.Contains("no longer available", error.Message, StringComparison.OrdinalIgnoreCase);
            await channel.SendAsync(
                new PreviewImageMetadataClose(metadataRequestId),
                timeout.Token);
        }
        finally
        {
            hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    private static async Task ReceiveStaticImagePreviewAsync(
        PipeChannel channel,
        Process host,
        string requestId,
        CancellationToken cancellationToken,
        string? canceledRequestId = null)
    {
        PreviewSurface? surface = null;
        PreviewReady? ready = null;
        PreviewImageWaveform? waveform = null;
        PreviewImageThumbnail? thumbnail = null;
        // Match RasterHostSupervisor: keep draining sidecars while release writes are
        // pending. A stale close can wait behind the host's thumbnail publication.
        Task? canceledRelease = null;
        Task? currentRelease = null;
        while (surface is null || ready is null || waveform is null || thumbnail is null)
        {
            ControlMessage message = await channel.ReceiveAsync(cancellationToken)
                ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before completing the parent image preview.");
            // Output may have been queued before the host processed close. Dispose its transfer
            // without letting it satisfy the replacement request's completion conditions.
            if (canceledRequestId is not null)
            {
                switch (message)
                {
                    case PreviewSurface canceledSurface when canceledSurface.RequestId == canceledRequestId:
                        Assert.Null(canceledRelease);
                        canceledRelease = channel.SendAsync(new PreviewSurfaceRelease(canceledSurface.TransferId), cancellationToken);
                        continue;
                    case PreviewReady canceledReady when canceledReady.RequestId == canceledRequestId:
                    case PreviewImageWaveform canceledWaveform when canceledWaveform.RequestId == canceledRequestId:
                    case PreviewImageThumbnail canceledThumbnail when canceledThumbnail.RequestId == canceledRequestId:
                    case PreviewError canceledError when canceledError.RequestId == canceledRequestId:
                        continue;
                }
            }
            if (message is PreviewError error)
                throw new Xunit.Sdk.XunitException(error.Message);
            if (message is PreviewSurface receivedSurface)
            {
                surface = receivedSurface;
                using var localSurfaceHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(
                    WindowsHandleTransfer.DuplicateHandleFromProcess(host.SafeHandle, surface.SharedHandle),
                    ownsHandle: true);
                Assert.False(localSurfaceHandle.IsInvalid);
                Assert.Null(currentRelease);
                currentRelease = channel.SendAsync(
                    new PreviewSurfaceRelease(surface.TransferId),
                    cancellationToken);
            }
            ready = message as PreviewReady ?? ready;
            waveform = message as PreviewImageWaveform ?? waveform;
            if (message is PreviewImageThumbnail receivedThumbnail)
            {
                Assert.NotNull(ready); // Optional sidecars must follow readiness, never delay it.
                thumbnail = receivedThumbnail;
            }
        }

        Assert.NotNull(currentRelease);
        await Task.WhenAll(currentRelease, canceledRelease ?? Task.CompletedTask);
        Assert.Equal(requestId, ready.RequestId);
        Assert.Equal(requestId, surface.RequestId);
        Assert.Equal(requestId, waveform.RequestId);
        Assert.Equal(requestId, thumbnail.RequestId);
        Assert.True(thumbnail.HasValidPixels());
        Assert.Contains(Enumerable.Range(0, thumbnail.Width * thumbnail.Height),
            pixel => thumbnail.Bgra[pixel * 4 + 3] > 0);
    }

    private static bool TryOverwriteFile(string path)
    {
        try
        {
            File.WriteAllText(path, "released");
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void WriteMixedPreviewLatencyReport(
        IReadOnlyCollection<MixedPreviewLatencySample> samples,
        bool cancelBeforeReceiving)
    {
        string? directory = Environment.GetEnvironmentVariable("QL_RASTER_LATENCY_REPORT_DIR");
        if (string.IsNullOrWhiteSpace(directory))
            return;

        Directory.CreateDirectory(directory);
        string suffix = cancelBeforeReceiving ? "cancel-before-receiving" : "normal";
        string path = Path.Combine(directory, $"mixed-format-{suffix}.json");
        var report = new MixedPreviewLatencyReport(
            "quicklook-next.raster-mixed-latency.v1",
            DateTimeOffset.UtcNow,
            cancelBeforeReceiving,
            samples);
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
    }

    private sealed record MixedPreviewLatencyReport(
        string Schema,
        DateTimeOffset GeneratedUtc,
        bool CancelBeforeReceiving,
        IReadOnlyCollection<MixedPreviewLatencySample> Samples);

    private sealed record MixedPreviewLatencySample(
        string Format,
        int Round,
        bool CancelBeforeReceiving,
        double OpenToCompleteMs,
        double? CancelToReadyMs,
        double CloseToWritableMs);

    private static byte[] CreateOnePixelBmp()
    {
        byte[] bytes = new byte[58];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(34), 4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(38), 3780);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(42), 3780);
        bytes[56] = 0xFF;
        return bytes;
    }

    /// <summary>24-bit bottom-up BMP with a vertical gradient; width must keep rows 4-byte aligned.</summary>
    private static byte[] CreateGradientBmp(int width, int height)
    {
        int rowBytes = width * 3;
        Assert.Equal(0, rowBytes % 4);
        const int pixelOffset = 54;
        byte[] bytes = new byte[pixelOffset + rowBytes * height];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), pixelOffset);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(34), rowBytes * height);
        for (int y = 0; y < height; y++)
        {
            byte shade = (byte)(y * 255 / height);
            bytes.AsSpan(pixelOffset + y * rowBytes, rowBytes).Fill(shade);
        }
        return bytes;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
            await Task.Delay(20, cancellationToken);
    }
}
