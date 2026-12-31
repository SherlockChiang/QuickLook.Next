using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using QuickLook.Next.ParserHost;
using Xunit;

namespace QuickLook.Next.ParserHost.IntegrationTests;

[Collection("ParserHost integration")]
public sealed partial class ParserHostIntegrationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TransferredHandleReleaseTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Repeated_handle_previews_release_sources_without_linear_handle_growth()
    {
        const int cycleCount = 32;
        const int handleGrowthBudget = 12;
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-cycle-source.bin");
        string logicalPath = Path.Combine(tempDirectory, "opencode.json");

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            int baselineHandles = 0;
            int peakHandles = 0;
            for (int cycle = 0; cycle <= cycleCount; cycle++)
            {
                string contents = $$"""{"theme":"system","cycle":{{cycle}},"enabled":true}""";
                await File.WriteAllTextAsync(sourcePath, contents, timeout.Token);
                string requestId = Guid.NewGuid().ToString("n");
                var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
                long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                var probe = new FileProbe(logicalPath, ".json", "{"u8.ToArray())
                {
                    Kind = "text",
                    Size = pinned.Length,
                };
                await channel.SendAsync(
                    new PreviewOpenHandle(requestId, hostHandle, pinned.Length, logicalPath, probe),
                    timeout.Token);
                pinned.Handle.Dispose();

                PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
                Assert.Equal(contents, ready.TextContent);
                Assert.Equal("json", ready.TextLanguage);
                await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
                await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), timeout.Token);

                host.Refresh();
                if (cycle == 0)
                    baselineHandles = host.HandleCount;
                else
                    peakHandles = Math.Max(peakHandles, host.HandleCount);
            }

            Assert.InRange(peakHandles, 1, baselineHandles + handleGrowthBudget);
            Assert.False(File.Exists(logicalPath));
            Assert.False(Directory.Exists(Path.Combine(GetWritableRoot(host), "parser-input")));
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Retained_preview_source_lease_survives_parent_close_and_blocks_new_leases()
    {
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "QuickLookNextParserHostTests",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string path = Path.Combine(tempDirectory, "retained.zip");
        const string original = "retained source bytes";
        File.WriteAllText(path, original);

        var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
        var source = new RetainedPreviewSource(
            pinned.Handle,
            pinned.Length,
            "retained.zip",
            "archive",
            RetainedPreviewFollowUps.ArchiveEntry);
        Assert.True(source.TryAcquire(
            RetainedPreviewFollowUps.ArchiveEntry,
            out RetainedPreviewSourceLease? lease));
        Assert.NotNull(lease);

        source.Dispose();
        Assert.False(source.TryAcquire(
            RetainedPreviewFollowUps.ArchiveEntry,
            out RetainedPreviewSourceLease? rejected));
        Assert.Null(rejected);
        Assert.False(TryOverwriteFile(path, "replacement"));

        using (lease)
        using (var stream = new FileStream(lease.Handle, FileAccess.Read))
        using (var reader = new StreamReader(stream))
            Assert.Equal(original, reader.ReadToEnd());

        Assert.True(TryOverwriteFile(path, "released"));
        try { Directory.Delete(tempDirectory, recursive: true); } catch { }
    }

    [Fact]
    public async Task Host_rejects_bad_session_token_without_becoming_ready()
    {
        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);

        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token + "bad"), timeout.Token);

            Assert.Null(await channel.ReceiveAsync(timeout.Token));
            await host.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
        }
    }

    [Fact]
    public Task Host_rejects_control_message_before_authentication()
        => AssertRejectedAsync((channel, _, cancellationToken) =>
            channel.SendAsync(new PreviewClose(Guid.NewGuid().ToString("n")), cancellationToken));

    [Fact]
    public Task Host_rejects_authenticated_message_with_wrong_app_process_id()
        => AssertRejectedAsync((channel, token, cancellationToken) =>
            channel.SendAsync(new Hello(int.MaxValue, token), cancellationToken));

    [Fact]
    public Task Host_rejects_repeated_authentication()
        => AssertRejectedAsync(async (channel, token, cancellationToken) =>
        {
            await channel.SendAsync(new Hello(Environment.ProcessId, token), cancellationToken);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(cancellationToken));
            await channel.SendAsync(new Hello(Environment.ProcessId, token), cancellationToken);
        });

    [Fact]
    public async Task Authenticated_host_previews_generated_zip()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string zipPath = Path.Combine(tempDirectory, "sample.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using StreamWriter writer = new(archive.CreateEntry("folder/integration-marker.txt").Open());
            writer.Write("parser host integration");
        }

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);

        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var probe = new FileProbe(zipPath, ".zip", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "archive",
                Size = new FileInfo(zipPath).Length,
            };
            await channel.SendAsync(new PreviewOpen(requestId, zipPath, probe), timeout.Token);
            ControlMessage? response = await channel.ReceiveAsync(timeout.Token);
            PreviewReady ready = Assert.IsType<PreviewReady>(response);
            Assert.Equal(requestId, ready.RequestId);
            Assert.Equal("archive", ready.Kind);
            Assert.Contains(ready.Listing!.Items, item => item.Name.Contains("integration-marker.txt", StringComparison.Ordinal));
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Rar_handle_preview_returns_listing_only_and_releases_source()
    {
        // WinRAR 7.23 RAR5 archive containing one empty file named integration-marker.txt.
        byte[] rarBytes = Convert.FromBase64String(
            "UmFyIRoHAQAzkrXlCgEFBgAFAQGAgACmEn9SMgIDC4AABIAAIAAAAACAAAAWaW50ZWdyYXRpb24tbWFya2VyLnR4dAoDAmO3uH8tH90BHXdWUQMFBAA=");
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "QuickLookNextParserHostTests",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-source.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-logical.rar");
        await File.WriteAllBytesAsync(sourcePath, rarBytes);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);

        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                pinned.Handle,
                host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".rar", rarBytes[..8])
            {
                Kind = "archive",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(requestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();

            PreviewReady ready = Assert.IsType<PreviewReady>(
                await channel.ReceiveAsync(timeout.Token));
            PreviewListing listing = Assert.IsType<PreviewListing>(ready.Listing);
            Assert.Equal("archive", ready.Kind);
            Assert.Equal("archive", listing.ListingKind);
            Assert.Empty(listing.RootPath);
            Assert.False(listing.CanPreviewEntries);
            Assert.Contains(
                listing.Items,
                item => item.Name == "integration-marker.txt" && !item.IsFolder);
            Assert.False(File.Exists(logicalPath));
            Assert.False(Directory.Exists(
                Path.Combine(GetWritableRoot(host), "parser-input", "input-" + requestId)));
            await WaitUntilAsync(
                () => TryOverwriteFile(sourcePath, "released"),
                timeout.Token);
            await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Authenticated_host_previews_text_file()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string textPath = Path.Combine(tempDirectory, "cloud.config");
        await File.WriteAllTextAsync(textPath, "<configuration><add key=\"cloud\" /></configuration>");

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var probe = new FileProbe(textPath, ".config", [])
            {
                Kind = "text",
                Size = new FileInfo(textPath).Length,
            };
            await channel.SendAsync(new PreviewOpen(requestId, textPath, probe), timeout.Token);
            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(requestId, ready.RequestId);
            Assert.Contains("key=\"cloud\"", ready.TextContent);
            Assert.Equal("xml", ready.TextLanguage);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Handle_open_previews_SQLite_as_database_text()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string path = Path.Combine(tempDirectory, "sample.db");
        byte[] database = new byte[512];
        "SQLite format 3\0"u8.CopyTo(database);
        new byte[] { 0x02, 0x00 }.CopyTo(database, 16);
        database[18] = 1;
        database[19] = 1;
        new byte[] { 0, 0, 0, 1 }.CopyTo(database, 28);
        new byte[] { 0, 0, 0, 4 }.CopyTo(database, 44);
        new byte[] { 0, 0, 0, 1 }.CopyTo(database, 56);
        File.WriteAllBytes(path, database);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(path, ".db", database[..16])
            {
                Kind = "database",
                Size = pinned.Length,
                ModifiedUnix = 123,
            };
            await channel.SendAsync(
                new PreviewOpenSqliteHandles(
                    requestId,
                    hostHandle,
                    pinned.Length,
                    0,
                    0,
                    0,
                    0,
                    path,
                    probe),
                timeout.Token);
            pinned.Handle.Dispose();

            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal("database", ready.Kind);
            Assert.Contains("Format: SQLite 3", ready.TextContent);
            Assert.Contains("Page size: 512 bytes", ready.TextContent);
            Assert.Null(ready.MediaPath);
            Assert.False(Directory.Exists(
                Path.Combine(GetWritableRoot(host), "parser-input", "input-" + requestId)));
            await WaitUntilAsync(() => TryOverwriteFile(path, "released SQLite main handle"), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Handle_open_preserves_SQLite_WAL_identity()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string path = Path.Combine(tempDirectory, "sample.db-wal");
        byte[] page = CreateMinimalSqliteDatabase(userVersion: 7);
        byte[] wal = CreateSqliteWal(page, committedPages: 1);
        File.WriteAllBytes(path, wal);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(path, ".db-wal", wal[..16])
            {
                Kind = "database",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenSqliteHandles(
                    requestId,
                    hostHandle,
                    pinned.Length,
                    0,
                    0,
                    0,
                    0,
                    path,
                    probe),
                timeout.Token);
            pinned.Handle.Dispose();

            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Contains("Format: SQLite write-ahead log", ready.TextContent);
            Assert.Contains("Frames observed: 1", ready.TextContent);
            Assert.False(Directory.Exists(
                Path.Combine(GetWritableRoot(host), "parser-input", "input-" + requestId)));
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SQLite_handle_bundle_applies_committed_WAL_without_using_logical_paths()
    {
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "QuickLookNextParserHostTests",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string mainPath = Path.Combine(tempDirectory, "physical-main.bin");
        string walPath = Path.Combine(tempDirectory, "physical-wal.bin");
        string shmPath = Path.Combine(tempDirectory, "physical-shm.bin");
        byte[] main = CreateMinimalSqliteDatabase(userVersion: 1);
        byte[] committedPage = CreateMinimalSqliteDatabase(userVersion: 42);
        byte[] wal = CreateSqliteWal(committedPage, committedPages: 1);
        File.WriteAllBytes(mainPath, main);
        File.WriteAllBytes(walPath, wal);
        File.WriteAllBytes(shmPath, []);

        string pipeName =
            $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinnedMain = WindowsHandleTransfer.OpenPinnedReadOnlyFile(mainPath);
            var pinnedWal = WindowsHandleTransfer.OpenPinnedReadOnlyFile(walPath);
            var pinnedShm = WindowsHandleTransfer.OpenPinnedReadOnlyFile(shmPath);
            long hostMain =
                WindowsHandleTransfer.DuplicateFileToProcess(pinnedMain.Handle, host.SafeHandle);
            long hostWal =
                WindowsHandleTransfer.DuplicateFileToProcess(pinnedWal.Handle, host.SafeHandle);
            long hostShm =
                WindowsHandleTransfer.DuplicateFileToProcess(pinnedShm.Handle, host.SafeHandle);
            string nonexistentLogicalPath = Path.Combine(
                tempDirectory,
                "does-not-exist",
                "logical.db");
            var probe = new FileProbe(nonexistentLogicalPath, ".db", main[..16])
            {
                Kind = "database",
                Size = pinnedMain.Length,
            };
            await channel.SendAsync(
                new PreviewOpenSqliteHandles(
                    requestId,
                    hostMain,
                    pinnedMain.Length,
                    hostWal,
                    pinnedWal.Length,
                    hostShm,
                    pinnedShm.Length,
                    nonexistentLogicalPath,
                    probe),
                timeout.Token);
            pinnedMain.Handle.Dispose();
            pinnedWal.Handle.Dispose();
            pinnedShm.Handle.Dispose();

            PreviewReady ready = Assert.IsType<PreviewReady>(
                await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(requestId, ready.RequestId);
            Assert.Equal("database", ready.Kind);
            Assert.Contains("User version: 42", ready.TextContent);
            Assert.DoesNotContain("User version: 1", ready.TextContent);
            Assert.Contains("WAL", ready.TextContent, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(
                Path.Combine(GetWritableRoot(host), "parser-input", "input-" + requestId)));
            await WaitUntilAsync(
                () => TryOverwriteFile(mainPath, "released main")
                    && TryOverwriteFile(walPath, "released wal")
                    && TryOverwriteFile(shmPath, "released shm"),
                timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SQLite_handle_bundle_rejects_invalid_optional_tuple_and_releases_main()
    {
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "QuickLookNextParserHostTests",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string mainPath = Path.Combine(tempDirectory, "invalid-tuple.db");
        byte[] main = CreateMinimalSqliteDatabase(userVersion: 3);
        File.WriteAllBytes(mainPath, main);

        string pipeName =
            $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinnedMain = WindowsHandleTransfer.OpenPinnedReadOnlyFile(mainPath);
            long hostMain =
                WindowsHandleTransfer.DuplicateFileToProcess(pinnedMain.Handle, host.SafeHandle);
            var probe = new FileProbe(mainPath, ".db", main[..16])
            {
                Kind = "database",
                Size = pinnedMain.Length,
            };
            await channel.SendAsync(
                new PreviewOpenSqliteHandles(
                    requestId,
                    hostMain,
                    pinnedMain.Length,
                    0,
                    1,
                    0,
                    0,
                    mainPath,
                    probe),
                timeout.Token);
            pinnedMain.Handle.Dispose();

            PreviewError error = Assert.IsType<PreviewError>(
                await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(requestId, error.RequestId);
            Assert.Equal("Preview failed.", error.Message);
            Assert.Equal(PreviewErrorCodes.ContentFailed, error.Code);
            Assert.Equal("adopt-sqlite-handle", error.Phase);
            await WaitUntilAsync(
                () => TryOverwriteFile(mainPath, "released after invalid tuple"),
                timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Handle_open_keeps_original_text_when_source_path_is_replaced()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string path = Path.Combine(tempDirectory, "pinned.txt");
        const string original = "original pinned content";
        File.WriteAllText(path, original);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenReadOnlyFile(path);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(path, ".txt", "original"u8.ToArray())
            {
                Kind = "text",
                Size = pinned.Length,
            };
            string renamedOriginal = Path.Combine(tempDirectory, "renamed-original.txt");
            File.Move(path, renamedOriginal);
            File.WriteAllText(path, "replacement content");
            await channel.SendAsync(new PreviewOpenHandle(requestId, hostHandle, pinned.Length, path, probe), timeout.Token);
            pinned.Handle.Dispose();

            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Contains(original, ready.TextContent);
            Assert.DoesNotContain("replacement content", ready.TextContent);

            string anchorDirectory = Path.Combine(
                GetWritableRoot(host), "parser-input", "input-" + requestId);
            Assert.False(Directory.Exists(anchorDirectory));
            await WaitUntilAsync(
                () => TryOverwriteFile(renamedOriginal, "released handle"),
                timeout.Token);
            await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("README.md", "# HANDLE Markdown\n\nRust owns parsing.", "markdown", null)]
    [InlineData("资料.csv", "name,value\nRust,handle", "table", ",")]
    [InlineData("data.tsv", "name\tvalue\nRust\thandle", "table", "\t")]
    [InlineData("opencode.json", "{\"theme\":\"system\",\"provider\":{\"enabled\":true}}", "text", null)]
    [InlineData("large.txt", "__LARGE_TEXT__", "text", null)]
    public async Task Handle_open_previews_text_formats_without_an_anchor(
        string fileName,
        string content,
        string expectedKind,
        string? expectedDelimiter)
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        const string tailMarker = "HANDLE-RETRY-TAIL";
        if (content == "__LARGE_TEXT__")
            content = new string('x', 96 * 1024) + tailMarker;
        string sourcePath = Path.Combine(tempDirectory, "physical-source.bin");
        string logicalPath = Path.Combine(tempDirectory, fileName);
        await File.WriteAllTextAsync(sourcePath, content);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, Path.GetExtension(logicalPath), [])
            {
                Kind = "text",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(requestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();

            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(requestId, ready.RequestId);
            Assert.Equal(expectedKind, ready.Kind);
            if (expectedKind == "markdown")
            {
                Assert.Equal(fileName, ready.Title);
                Assert.NotEmpty(Assert.IsType<PreviewMarkdown>(ready.Markdown).Blocks);
            }
            else if (expectedKind == "table")
            {
                Assert.StartsWith(fileName, ready.Title, StringComparison.Ordinal);
                PreviewTable table = Assert.IsType<PreviewTable>(ready.Table);
                Assert.Equal(expectedDelimiter, table.Delimiter);
                Assert.Equal(["name", "value"], table.Headers);
                Assert.Contains(table.Rows, row => row.Cells.SequenceEqual(["Rust", "handle"]));
            }
            else if (fileName == "large.txt")
                Assert.EndsWith(tailMarker, Assert.IsType<string>(ready.TextContent), StringComparison.Ordinal);
            else
            {
                Assert.Equal(content, Assert.IsType<string>(ready.TextContent));
                Assert.Equal("json", ready.TextLanguage);
            }

            string anchorDirectory = Path.Combine(
                GetWritableRoot(host), "parser-input", "input-" + requestId);
            Assert.False(Directory.Exists(anchorDirectory));
            await WaitUntilAsync(
                () => TryOverwriteFile(sourcePath, "released handle"),
                timeout.Token);
            await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("executable", "logical-demo.exe", false)]
    [InlineData("torrent", "logical-demo.torrent", false)]
    [InlineData("torrent", "broken.torrent", true)]
    [InlineData("mail", "logical-demo.eml", false)]
    public async Task Handle_open_previews_binary_formats_without_an_anchor(
        string kind,
        string logicalName,
        bool malformed)
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-source.bin");
        string logicalPath = Path.Combine(tempDirectory, logicalName);
        byte[] content = malformed
            ? "not-bencode"u8.ToArray()
            : kind == "executable"
            ? CreateMinimalPe()
            : kind == "mail"
            ? "From: sender@example.test\r\nSubject: Pinned Outlook integration\r\n\r\nbody"u8.ToArray()
            : "d8:announce16:https://tracker/4:infod6:lengthi123e4:name10:sample.binee"u8.ToArray();
        await File.WriteAllBytesAsync(sourcePath, content);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, Path.GetExtension(logicalPath), content[..Math.Min(16, content.Length)])
            {
                Kind = kind,
                Size = pinned.Length,
            };
            Assert.False(File.Exists(logicalPath));
            await channel.SendAsync(
                new PreviewOpenHandle(requestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();

            ControlMessage? response = await channel.ReceiveAsync(timeout.Token);
            if (malformed)
            {
                PreviewError error = Assert.IsType<PreviewError>(response);
                Assert.Equal(requestId, error.RequestId);
                Assert.Contains("malformed", error.Message, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                PreviewReady ready = Assert.IsType<PreviewReady>(response);
                Assert.Equal(requestId, ready.RequestId);
                Assert.Equal(kind, ready.Kind);
                if (kind == "executable")
                {
                    Assert.Equal("logical-demo.exe - x64", ready.Title);
                    Assert.Contains(new PreviewFact("architecture", "x64"), ready.Card!.UsableFacts);
                }
                else if (kind == "mail")
                {
                    Assert.Contains("Subject: Pinned Outlook integration", ready.TextContent);
                    Assert.Contains("From: sender@example.test", ready.TextContent);
                }
                else
                {
                    Assert.Equal("sample.bin - 1 files", ready.Title);
                    PreviewListing listing = Assert.IsType<PreviewListing>(ready.Listing);
                    Assert.Equal("torrent", listing.ListingKind);
                    Assert.Contains("https://tracker/", listing.Summary);
                    Assert.Contains(listing.Items, item => item.Name == "sample.bin");
                }
            }

            string anchorDirectory = Path.Combine(
                GetWritableRoot(host), "parser-input", "input-" + requestId);
            Assert.False(Directory.Exists(anchorDirectory));
            await WaitUntilAsync(
                () => TryOverwriteFile(sourcePath, "released handle"),
                timeout.Token);
            await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Unsupported_handle_kind_fails_closed_without_materializing_a_path()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-source.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-database.db");
        await File.WriteAllBytesAsync(sourcePath, "SQLite format 3\0"u8.ToArray());

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".db", "SQLite format 3\0"u8.ToArray())
            {
                Kind = "database",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(requestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();

            PreviewError error = Assert.IsType<PreviewError>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(requestId, error.RequestId);
            Assert.Contains("HANDLE preview kind is not supported", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(logicalPath));
            Assert.False(Directory.Exists(Path.Combine(GetWritableRoot(host), "parser-input")));
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released handle"), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Duplicate_handle_request_ID_releases_every_transferred_handle()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string firstPath = Path.Combine(tempDirectory, "first.txt");
        string secondPath = Path.Combine(tempDirectory, "second.txt");
        await File.WriteAllTextAsync(firstPath, new string('x', 512 * 1024));
        await File.WriteAllTextAsync(secondPath, "duplicate");

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var first = WindowsHandleTransfer.OpenPinnedReadOnlyFile(firstPath);
            var second = WindowsHandleTransfer.OpenPinnedReadOnlyFile(secondPath);
            long firstHostHandle = WindowsHandleTransfer.DuplicateFileToProcess(first.Handle, host.SafeHandle);
            long secondHostHandle = WindowsHandleTransfer.DuplicateFileToProcess(second.Handle, host.SafeHandle);
            var firstProbe = new FileProbe(firstPath, ".txt", [])
            {
                Kind = "text",
                Size = first.Length,
            };
            var secondProbe = new FileProbe(secondPath, ".txt", [])
            {
                Kind = "text",
                Size = second.Length,
            };

            await channel.SendAsync(
                new PreviewOpenHandle(requestId, firstHostHandle, first.Length, firstPath, firstProbe),
                timeout.Token);
            await channel.SendAsync(
                new PreviewOpenHandle(requestId, secondHostHandle, second.Length, secondPath, secondProbe),
                timeout.Token);
            first.Handle.Dispose();
            second.Handle.Dispose();

            PreviewError? duplicateError = null;
            bool previewReadyReceived = false;
            for (int responseCount = 0; responseCount < 2 && duplicateError is null; responseCount++)
            {
                ControlMessage? response = await channel.ReceiveAsync(timeout.Token);
                if (response is PreviewError error)
                    duplicateError = error;
                else
                {
                    Assert.IsType<PreviewReady>(response);
                    previewReadyReceived = true;
                }
            }
            Assert.NotNull(duplicateError);
            Assert.Equal(requestId, duplicateError.RequestId);
            Assert.Contains("Duplicate request ID", duplicateError.Message, StringComparison.Ordinal);

            // The duplicate response is immediate, but the first native worker owns its transferred
            // HANDLE until cooperative cancellation returns. Give that cleanup an independent bound so
            // hosted-runner startup/response time cannot consume its release budget.
            using var releaseTimeout = new CancellationTokenSource(TransferredHandleReleaseTimeout);
            await WaitForDuplicateHandleReleaseAsync(
                channel,
                requestId,
                previewReadyReceived,
                () => TryOverwriteFile(firstPath, "first released")
                      && TryOverwriteFile(secondPath, "second released"),
                releaseTimeout.Token);
            await channel.SendAsync(new PreviewClose(requestId), releaseTimeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Duplicate_SQLite_handle_request_ID_releases_both_handle_bundles()
    {
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "QuickLookNextParserHostTests",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string firstMainPath = Path.Combine(tempDirectory, "first.db");
        string firstWalPath = firstMainPath + "-wal";
        string firstShmPath = firstMainPath + "-shm";
        string secondMainPath = Path.Combine(tempDirectory, "second.db");
        string secondWalPath = secondMainPath + "-wal";
        string secondShmPath = secondMainPath + "-shm";
        byte[] firstMainBytes = CreateMinimalSqliteDatabase(userVersion: 1);
        byte[] secondMainBytes = CreateMinimalSqliteDatabase(userVersion: 2);
        byte[] firstWalBytes = CreateSqliteWal(
            CreateMinimalSqliteDatabase(userVersion: 11),
            committedPages: 1);
        File.WriteAllBytes(firstMainPath, firstMainBytes);
        File.WriteAllBytes(firstWalPath, firstWalBytes);
        using (var paddedWal = new FileStream(
            firstWalPath,
            FileMode.Open,
            FileAccess.Write,
            FileShare.None))
        {
            paddedWal.SetLength(NativeAbi.MaxSqliteWalBytes);
        }
        File.WriteAllBytes(firstShmPath, []);
        File.WriteAllBytes(secondMainPath, secondMainBytes);
        File.WriteAllBytes(secondWalPath, []);
        File.WriteAllBytes(secondShmPath, []);

        string pipeName =
            $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var firstMain = WindowsHandleTransfer.OpenPinnedReadOnlyFile(firstMainPath);
            var firstWal = WindowsHandleTransfer.OpenPinnedReadOnlyFile(firstWalPath);
            var firstShm = WindowsHandleTransfer.OpenPinnedReadOnlyFile(firstShmPath);
            var secondMain = WindowsHandleTransfer.OpenPinnedReadOnlyFile(secondMainPath);
            var secondWal = WindowsHandleTransfer.OpenPinnedReadOnlyFile(secondWalPath);
            var secondShm = WindowsHandleTransfer.OpenPinnedReadOnlyFile(secondShmPath);
            long firstRemoteMain =
                WindowsHandleTransfer.DuplicateFileToProcess(firstMain.Handle, host.SafeHandle);
            long firstRemoteWal =
                WindowsHandleTransfer.DuplicateFileToProcess(firstWal.Handle, host.SafeHandle);
            long firstRemoteShm =
                WindowsHandleTransfer.DuplicateFileToProcess(firstShm.Handle, host.SafeHandle);
            long secondRemoteMain =
                WindowsHandleTransfer.DuplicateFileToProcess(secondMain.Handle, host.SafeHandle);
            long secondRemoteWal =
                WindowsHandleTransfer.DuplicateFileToProcess(secondWal.Handle, host.SafeHandle);
            long secondRemoteShm =
                WindowsHandleTransfer.DuplicateFileToProcess(secondShm.Handle, host.SafeHandle);
            var firstProbe = new FileProbe(firstMainPath, ".db", firstMainBytes[..16])
            {
                Kind = "database",
                Size = firstMain.Length,
            };
            var secondProbe = new FileProbe(secondMainPath, ".db", secondMainBytes[..16])
            {
                Kind = "database",
                Size = secondMain.Length,
            };

            await channel.SendAsync(
                new PreviewOpenSqliteHandles(
                    requestId,
                    firstRemoteMain,
                    firstMain.Length,
                    firstRemoteWal,
                    firstWal.Length,
                    firstRemoteShm,
                    firstShm.Length,
                    firstMainPath,
                    firstProbe),
                timeout.Token);
            await channel.SendAsync(
                new PreviewOpenSqliteHandles(
                    requestId,
                    secondRemoteMain,
                    secondMain.Length,
                    secondRemoteWal,
                    secondWal.Length,
                    secondRemoteShm,
                    secondShm.Length,
                    secondMainPath,
                    secondProbe),
                timeout.Token);
            firstMain.Handle.Dispose();
            firstWal.Handle.Dispose();
            firstShm.Handle.Dispose();
            secondMain.Handle.Dispose();
            secondWal.Handle.Dispose();
            secondShm.Handle.Dispose();

            PreviewError? duplicateError = null;
            bool previewReadyReceived = false;
            for (int responseCount = 0; responseCount < 2 && duplicateError is null; responseCount++)
            {
                ControlMessage response =
                    Assert.IsAssignableFrom<ControlMessage>(
                        await channel.ReceiveAsync(timeout.Token));
                if (response is PreviewError error
                    && error.Message.Contains("Duplicate request ID", StringComparison.Ordinal))
                {
                    duplicateError = error;
                }
                else
                {
                    Assert.Equal(
                        requestId,
                        Assert.IsType<PreviewReady>(response).RequestId);
                    previewReadyReceived = true;
                }
            }
            Assert.NotNull(duplicateError);
            Assert.Equal(requestId, duplicateError.RequestId);

            using var releaseTimeout = new CancellationTokenSource(TransferredHandleReleaseTimeout);
            string[] paths =
            [
                firstMainPath,
                firstWalPath,
                firstShmPath,
                secondMainPath,
                secondWalPath,
                secondShmPath,
            ];
            await WaitForDuplicateHandleReleaseAsync(
                channel,
                requestId,
                previewReadyReceived,
                () => paths.All(path => TryOverwriteFile(path, "released SQLite bundle")),
                releaseTimeout.Token);
            Assert.False(Directory.Exists(
                Path.Combine(GetWritableRoot(host), "parser-input", "input-" + requestId)));
            await channel.SendAsync(new PreviewClose(requestId), releaseTimeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Invalid_handle_envelope_releases_the_transferred_handle()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "invalid-envelope.txt");
        await File.WriteAllTextAsync(sourcePath, "owned before validation");

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var mismatchedProbe = new FileProbe(sourcePath, ".txt", [])
            {
                Kind = "text",
                Size = pinned.Length + 1,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(requestId, hostHandle, pinned.Length, sourcePath, mismatchedProbe),
                timeout.Token);
            pinned.Handle.Dispose();

            PreviewError error = Assert.IsType<PreviewError>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(requestId, error.RequestId);
            Assert.Contains("Invalid handle preview request", error.Message, StringComparison.Ordinal);
            await WaitUntilAsync(
                () => TryOverwriteFile(sourcePath, "released after rejection"),
                timeout.Token);
            await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Authenticated_host_previews_certificate_file()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string certificatePath = Path.Combine(tempDirectory, "cloud.cer");
        using (RSA rsa = RSA.Create(2048))
        {
            var request = new CertificateRequest("CN=QuickLook Cloud Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            await File.WriteAllBytesAsync(certificatePath, certificate.Export(X509ContentType.Cert));
        }

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var probe = new FileProbe(certificatePath, ".cer", [])
            {
                Kind = "certificate",
                Size = new FileInfo(certificatePath).Length,
            };
            await channel.SendAsync(new PreviewOpen(requestId, certificatePath, probe), timeout.Token);
            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(requestId, ready.RequestId);
            Assert.Contains("CN=QuickLook Cloud Test", ready.TextContent);
            Assert.Contains("Thumbprint:", ready.TextContent);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Certificate_handle_preview_reads_bounded_bytes_without_an_input_anchor()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-certificate.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-logical.cer");
        using (RSA rsa = RSA.Create(2048))
        {
            var request = new CertificateRequest("CN=QuickLook Handle Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            await File.WriteAllBytesAsync(sourcePath, certificate.Export(X509ContentType.Cert));
        }

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".cer", [])
            {
                Kind = "certificate",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(requestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();

            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(requestId, ready.RequestId);
            Assert.Contains("CN=QuickLook Handle Test", ready.TextContent);
            Assert.Contains("Thumbprint:", ready.TextContent);
            Assert.False(Directory.Exists(Path.Combine(
                GetWritableRoot(host), "parser-input", "input-" + requestId)));
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), timeout.Token);

            string pemSourcePath = Path.Combine(tempDirectory, "physical-pem.bin");
            string pemLogicalPath = Path.Combine(tempDirectory, "missing-logical.pem");
            using (RSA rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest("CN=QuickLook PEM Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
                await File.WriteAllTextAsync(pemSourcePath, certificate.ExportCertificatePem());
            }
            string pemRequestId = Guid.NewGuid().ToString("n");
            var pemPinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(pemSourcePath);
            long pemHostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pemPinned.Handle, host.SafeHandle);
            await channel.SendAsync(new PreviewOpenHandle(
                pemRequestId,
                pemHostHandle,
                pemPinned.Length,
                pemLogicalPath,
                new FileProbe(pemLogicalPath, ".pem", [])
                {
                    Kind = "certificate",
                    Size = pemPinned.Length,
                }), timeout.Token);
            pemPinned.Handle.Dispose();
            PreviewReady pemReady = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Contains("CN=QuickLook PEM Test", pemReady.TextContent);
            Assert.False(Directory.Exists(Path.Combine(
                GetWritableRoot(host), "parser-input", "input-" + pemRequestId)));
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Archive_handle_preview_uses_retained_parent_for_entry_extraction()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-archive.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-logical.zip");
        const string entryName = "folder/retained-marker.txt";
        const string contents = "retained HANDLE archive entry";
        using (var archive = ZipFile.Open(sourcePath, ZipArchiveMode.Create))
            WriteEntry(archive, entryName, contents);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        // Use the App's real write-restricted token. Only the host's own root gets a write grant.
        string writableRoot = Path.Combine(tempDirectory, "host");
        Directory.CreateDirectory(writableRoot);
        App.HostProcessLauncher.GrantRestrictedWriteAccess(writableRoot);
        Directory.CreateDirectory(Path.Combine(writableRoot, "logs"));
        await using var pipe = App.HostProcessLauncher.CreateWriteRestrictedPipe(pipeName);
        using var job = new App.HostProcessJob((nint)(512L * 1024 * 1024));
        using Process host = App.HostProcessLauncher.StartRestricted(
            Path.Combine(AppContext.BaseDirectory, "ParserHost", "QuickLook.Next.ParserHost.exe"),
            ["--pipe", pipeName, "--session-token", token, "--writable-root", writableRoot],
            job, restrictWrites: true);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string previewRequestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".zip", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "archive",
                Size = pinned.Length,
            };
            Assert.False(File.Exists(logicalPath));
            await channel.SendAsync(
                new PreviewOpenHandle(previewRequestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();

            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            PreviewListing listing = Assert.IsType<PreviewListing>(ready.Listing);
            Assert.Equal("archive", listing.ListingKind);
            Assert.Empty(listing.RootPath);
            Assert.Contains(listing.Items, item => item.Path == entryName);
            string anchorDirectory = Path.Combine(
                writableRoot, "parser-input", "input-" + previewRequestId);
            Assert.False(Directory.Exists(anchorDirectory));
            Assert.False(TryOverwriteFile(sourcePath, "replacement"));

            string missingParentRequestId = Guid.NewGuid().ToString("n");
            var missingParentOutput = CreateArchiveOutput(tempDirectory, missingParentRequestId);
            using FileStream missingParentWriter = missingParentOutput.Writer;
            long missingParentOutputHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                missingParentWriter.SafeFileHandle,
                host.SafeHandle);
            await channel.SendAsync(new ArchiveEntryExtract(
                missingParentRequestId,
                sourcePath,
                entryName,
                missingParentOutputHandle,
                NativeAbi.MaxArchiveEntryOutputBytes)
            {
                ParentPreviewRequestId = Guid.NewGuid().ToString("n"),
            }, timeout.Token);
            PreviewError missingParentError =
                Assert.IsType<PreviewError>(await channel.ReceiveAsync(timeout.Token));
            Assert.Contains("parent", missingParentError.Message, StringComparison.OrdinalIgnoreCase);
            using (FileStream missingParentReader = await WaitForArchiveOutputReaderAsync(
                missingParentWriter,
                missingParentOutput.Path,
                timeout.Token))
            {
                Assert.Equal(0, missingParentReader.Length);
            }

            string extractRequestId = Guid.NewGuid().ToString("n");
            var output = CreateArchiveOutput(tempDirectory, extractRequestId);
            using FileStream outputWriter = output.Writer;
            long remoteOutputHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                outputWriter.SafeFileHandle,
                host.SafeHandle);
            await channel.SendAsync(new ArchiveEntryExtract(
                extractRequestId,
                "",
                entryName,
                remoteOutputHandle,
                NativeAbi.MaxArchiveEntryOutputBytes)
            {
                ParentPreviewRequestId = previewRequestId,
            }, timeout.Token);
            ArchiveEntryExtracted extracted =
                Assert.IsType<ArchiveEntryExtracted>(await channel.ReceiveAsync(timeout.Token));
            AssertArchiveOutputResponse(extracted, extractRequestId, entryName);
            {
                using FileStream entryStream = await WaitForArchiveOutputReaderAsync(
                    outputWriter,
                    output.Path,
                    timeout.Token);
                Assert.Equal(extracted.FileLength, entryStream.Length);
                using var reader = new StreamReader(entryStream);
                Assert.Equal(contents, await reader.ReadToEndAsync(timeout.Token));
            }

            Assert.Empty(EnumerateExtractionRoots(
                Path.Combine(writableRoot, "archive-preview")));
            await channel.SendAsync(new PreviewClose(previewRequestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host, writableRoot);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Repeated_parent_bound_archive_extractions_release_leases_handles_without_temp_roots()
    {
        const int cycleCount = 32;
        const int handleGrowthBudget = 12;
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-cycle-archive.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-cycle-archive.zip");
        const string entryName = "folder/cycle-marker.txt";
        const string contents = "repeated retained archive extraction";
        using (var archive = ZipFile.Open(sourcePath, ZipArchiveMode.Create))
            WriteEntry(archive, entryName, contents);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string previewRequestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".zip", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "archive",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(previewRequestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();
            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Contains(Assert.IsType<PreviewListing>(ready.Listing).Items, item => item.Path == entryName);
            Assert.False(TryOverwriteFile(sourcePath, "parent must remain retained"));

            string extractionRoot = Path.Combine(GetWritableRoot(host), "archive-preview");
            Assert.Empty(EnumerateExtractionRoots(extractionRoot));
            host.Refresh();
            int baselineHandles = host.HandleCount;
            int peakHandles = baselineHandles;
            for (int cycle = 0; cycle < cycleCount; cycle++)
            {
                string extractRequestId = Guid.NewGuid().ToString("n");
                var output = CreateArchiveOutput(tempDirectory, extractRequestId);
                using FileStream outputWriter = output.Writer;
                long remoteOutputHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                    outputWriter.SafeFileHandle,
                    host.SafeHandle);
                await channel.SendAsync(new ArchiveEntryExtract(
                    extractRequestId,
                    "",
                    entryName,
                    remoteOutputHandle,
                    NativeAbi.MaxArchiveEntryOutputBytes)
                {
                    ParentPreviewRequestId = previewRequestId,
                }, timeout.Token);
                ArchiveEntryExtracted extracted =
                    Assert.IsType<ArchiveEntryExtracted>(await channel.ReceiveAsync(timeout.Token));
                AssertArchiveOutputResponse(extracted, extractRequestId, entryName);
                using (FileStream entryStream = await WaitForArchiveOutputReaderAsync(
                    outputWriter,
                    output.Path,
                    timeout.Token))
                using (var reader = new StreamReader(entryStream))
                {
                    Assert.Equal(extracted.FileLength, entryStream.Length);
                    Assert.Equal(contents, await reader.ReadToEndAsync(timeout.Token));
                }
                Assert.Empty(EnumerateExtractionRoots(extractionRoot));
                host.Refresh();
                peakHandles = Math.Max(peakHandles, host.HandleCount);
            }

            Assert.InRange(peakHandles, 1, baselineHandles + handleGrowthBudget);
            Assert.False(File.Exists(logicalPath));
            Assert.False(TryOverwriteFile(sourcePath, "parent still retained"));
            await channel.SendAsync(new PreviewClose(previewRequestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Ebook_handle_preview_reads_valid_EPUB_without_an_anchor()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-ebook.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-logical.epub");
        using (var archive = ZipFile.Open(sourcePath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "META-INF/container.xml",
                "<container><rootfiles><rootfile full-path=\"OEBPS/content.opf\" media-type=\"application/oebps-package+xml\"/></rootfiles></container>");
            WriteEntry(archive, "OEBPS/content.opf",
                "<package><metadata><dc:title>HANDLE EPUB marker</dc:title></metadata><manifest><item id=\"c1\" href=\"chapter.xhtml\" media-type=\"application/xhtml+xml\"/></manifest><spine><itemref idref=\"c1\"/></spine></package>");
            WriteEntry(archive, "OEBPS/chapter.xhtml",
                "<html><body><h1>Direct reader chapter</h1><p>Exact source content.</p></body></html>");
        }

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".epub", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "ebook",
                Size = pinned.Length,
            };
            Assert.False(File.Exists(logicalPath));
            await channel.SendAsync(
                new PreviewOpenHandle(requestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();

            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal("ebook", ready.Kind);
            Assert.Equal("HANDLE EPUB marker - epub", ready.Title);
            Assert.Contains("Direct reader chapter", ready.TextContent);
            Assert.Equal("markdown", ready.TextFormat);
            string anchorDirectory = Path.Combine(
                GetWritableRoot(host), "parser-input", "input-" + requestId);
            Assert.False(Directory.Exists(anchorDirectory));
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), timeout.Token);

            await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Ebook_handle_archive_fallback_keeps_parent_entry_interactive()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-fallback.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-fallback.epub");
        const string entryName = "Text/fallback-marker.txt";
        const string contents = "EPUB archive fallback entry";
        using (var archive = ZipFile.Open(sourcePath, ZipArchiveMode.Create))
            WriteEntry(archive, entryName, contents);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string previewRequestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".epub", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "ebook",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(previewRequestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();

            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            PreviewListing listing = Assert.IsType<PreviewListing>(ready.Listing);
            Assert.Equal("archive", listing.ListingKind);
            Assert.Empty(listing.RootPath);
            Assert.Contains(listing.Items, item => item.Path == entryName);
            string anchorDirectory = Path.Combine(
                GetWritableRoot(host), "parser-input", "input-" + previewRequestId);
            Assert.False(Directory.Exists(anchorDirectory));
            Assert.False(TryOverwriteFile(sourcePath, "replacement"));

            string extractRequestId = Guid.NewGuid().ToString("n");
            var output = CreateArchiveOutput(tempDirectory, extractRequestId);
            using FileStream outputWriter = output.Writer;
            long remoteOutputHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                outputWriter.SafeFileHandle,
                host.SafeHandle);
            await channel.SendAsync(new ArchiveEntryExtract(
                extractRequestId,
                "",
                entryName,
                remoteOutputHandle,
                NativeAbi.MaxArchiveEntryOutputBytes)
            {
                ParentPreviewRequestId = previewRequestId,
            }, timeout.Token);
            ArchiveEntryExtracted extracted =
                Assert.IsType<ArchiveEntryExtracted>(await channel.ReceiveAsync(timeout.Token));
            AssertArchiveOutputResponse(extracted, extractRequestId, entryName);
            {
                using FileStream entryStream = await WaitForArchiveOutputReaderAsync(
                    outputWriter,
                    output.Path,
                    timeout.Token);
                Assert.Equal(extracted.FileLength, entryStream.Length);
                using var reader = new StreamReader(entryStream);
                Assert.Equal(contents, await reader.ReadToEndAsync(timeout.Token));
            }

            Assert.Empty(EnumerateExtractionRoots(
                Path.Combine(GetWritableRoot(host), "archive-preview")));
            await channel.SendAsync(new PreviewClose(previewRequestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Archive_entry_writes_app_owned_output_without_host_handoff()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string zipPath = Path.Combine(tempDirectory, "extract.zip");
        const string entryName = "folder/extract-marker.txt";
        const string contents = "archive extraction integration";
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using StreamWriter writer = new(archive.CreateEntry(entryName).Open());
            writer.Write(contents);
        }

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var output = CreateArchiveOutput(tempDirectory, requestId);
            using FileStream outputWriter = output.Writer;
            long remoteOutputHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                outputWriter.SafeFileHandle,
                host.SafeHandle);
            await channel.SendAsync(new ArchiveEntryExtract(
                requestId,
                zipPath,
                entryName,
                remoteOutputHandle,
                NativeAbi.MaxArchiveEntryOutputBytes), timeout.Token);
            ArchiveEntryExtracted extracted = Assert.IsType<ArchiveEntryExtracted>(await channel.ReceiveAsync(timeout.Token));
            AssertArchiveOutputResponse(extracted, requestId, entryName);
            using FileStream entryStream = await WaitForArchiveOutputReaderAsync(
                outputWriter,
                output.Path,
                timeout.Token);
            Assert.Equal(extracted.FileLength, entryStream.Length);
            using var reader = new StreamReader(entryStream);
            Assert.Equal(contents, await reader.ReadToEndAsync(timeout.Token));
            Assert.Empty(EnumerateExtractionRoots(
                Path.Combine(GetWritableRoot(host), "archive-preview")));
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Invalid_archive_output_envelopes_adopt_and_close_transferred_handles()
    {
        string tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "QuickLookNextParserHostTests",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string zipPath = Path.Combine(tempDirectory, "invalid-output.zip");
        const string entryName = "entry.txt";
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            WriteEntry(archive, entryName, "unused");

        string pipeName =
            $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            foreach ((string requestedEntry, long capacity) in new[]
            {
                ("", NativeAbi.MaxArchiveEntryOutputBytes),
                (entryName, 0L),
                (entryName, NativeAbi.MaxArchiveEntryOutputBytes + 1),
            })
            {
                string requestId = Guid.NewGuid().ToString("n");
                var output = CreateArchiveOutput(tempDirectory, requestId);
                using FileStream outputWriter = output.Writer;
                long remoteOutputHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                    outputWriter.SafeFileHandle,
                    host.SafeHandle);
                await channel.SendAsync(new ArchiveEntryExtract(
                    requestId,
                    zipPath,
                    requestedEntry,
                    remoteOutputHandle,
                    capacity), timeout.Token);

                PreviewError error =
                    Assert.IsType<PreviewError>(await channel.ReceiveAsync(timeout.Token));
                Assert.Equal(requestId, error.RequestId);
                Assert.Contains("invalid", error.Message, StringComparison.OrdinalIgnoreCase);
                using FileStream outputReader = await WaitForArchiveOutputReaderAsync(
                    outputWriter,
                    output.Path,
                    timeout.Token);
                Assert.Equal(0, outputReader.Length);
            }

            Assert.Empty(EnumerateExtractionRoots(
                Path.Combine(GetWritableRoot(host), "archive-preview")));
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Generated_docx_returns_office_text_and_layout()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string docxPath = Path.Combine(tempDirectory, "sample.docx");
        using (var archive = ZipFile.Open(docxPath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "[Content_Types].xml",
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
            WriteEntry(archive, "_rels/.rels",
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
            WriteEntry(archive, "word/document.xml",
                "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>ParserHost DOCX marker</w:t></w:r></w:p><w:p><w:r><w:t>Second integration paragraph</w:t></w:r></w:p></w:body></w:document>");
        }

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            var probe = new FileProbe(docxPath, ".docx", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "office",
                Size = new FileInfo(docxPath).Length,
            };
            await channel.SendAsync(new PreviewOpen(requestId, docxPath, probe), timeout.Token);
            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));

            Assert.Equal("office", ready.Kind);
            Assert.Contains("ParserHost DOCX marker", ready.TextContent);
            Assert.Contains("Second integration paragraph", ready.TextContent);
            OfficeLayout layout = Assert.IsType<OfficeLayout>(ready.OfficeLayout);
            Assert.Equal("document", layout.LayoutKind);
            Assert.NotEmpty(layout.Pages);
            Assert.Equal(layout.Pages.Length, layout.RepresentedPageCount);
            Assert.True(layout.TotalPageCount >= layout.RepresentedPageCount);
            Assert.Equal(100, layout.PageLimit);
            Assert.Equal(
                ["ParserHost DOCX marker", "Second integration paragraph"],
                layout.Pages[0].Blocks!.Select(block => string.Concat(block.Paragraph!.Runs.Select(run => run.Text))));
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Generated_xlsx_pptx_and_pptm_return_office_layouts()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string xlsxPath = Path.Combine(tempDirectory, "sample.xlsx");
        using (var archive = ZipFile.Open(xlsxPath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "xl/worksheets/sheet1.xml",
                "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>ParserHost XLSX marker</t></is></c></row></sheetData></worksheet>");
        }
        string pptxPath = Path.Combine(tempDirectory, "sample.pptx");
        using (var archive = ZipFile.Open(pptxPath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "ppt/presentation.xml",
                "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"><p:sldSz cx=\"9144000\" cy=\"5143500\"/></p:presentation>");
            WriteEntry(archive, "ppt/slides/_rels/slide1.xml.rels",
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rIdLayout\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout\" Target=\"../slideLayouts/slideLayout1.xml\"/></Relationships>");
            WriteEntry(archive, "ppt/slideLayouts/slideLayout1.xml",
                "<p:sldLayout xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"><p:cSld><p:spTree><p:sp><p:nvSpPr><p:nvPr><p:ph/></p:nvPr></p:nvSpPr><p:spPr/></p:sp></p:spTree></p:cSld></p:sldLayout>");
            WriteEntry(archive, "ppt/slideLayouts/_rels/slideLayout1.xml.rels",
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rIdMaster\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster\" Target=\"../slideMasters/slideMaster1.xml\"/></Relationships>");
            WriteEntry(archive, "ppt/slideMasters/slideMaster1.xml",
                "<p:sldMaster xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"><p:cSld><p:spTree><p:sp><p:nvSpPr><p:nvPr><p:ph type=\"title\"/></p:nvPr></p:nvSpPr><p:spPr><a:xfrm><a:off x=\"914400\" y=\"457200\"/><a:ext cx=\"7315200\" cy=\"914400\"/></a:xfrm></p:spPr></p:sp></p:spTree></p:cSld></p:sldMaster>");
            WriteEntry(archive, "ppt/slides/slide1.xml",
                "<p:sld xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"><p:cSld><p:spTree><p:sp><p:nvSpPr><p:nvPr><p:ph/></p:nvPr></p:nvSpPr><p:spPr/><p:txBody><a:p><a:r><a:t>ParserHost PPTX marker</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>");
        }
        string pptmPath = Path.Combine(tempDirectory, "sample.pptm");
        File.Copy(pptxPath, pptmPath);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            PreviewReady xlsx = await PreviewOfficeAsync(channel, xlsxPath, timeout.Token);
            Assert.Contains("ParserHost XLSX marker", xlsx.TextContent);
            OfficeLayout workbook = Assert.IsType<OfficeLayout>(xlsx.OfficeLayout);
            Assert.Equal("workbook", workbook.LayoutKind);
            Assert.Equal(1, workbook.RepresentedPageCount);
            Assert.Equal(1, workbook.TotalPageCount);
            Assert.Equal(6, workbook.PageLimit);
            Assert.Contains(workbook.Pages.SelectMany(page => page.Cells), cell => cell.Text == "ParserHost XLSX marker");

            PreviewReady pptx = await PreviewOfficeAsync(channel, pptxPath, timeout.Token);
            string pptxText = Assert.IsType<string>(pptx.TextContent);
            Assert.Contains("ParserHost PPTX marker", pptxText);
            Assert.Equal(1, pptxText.Split("ParserHost PPTX marker", StringSplitOptions.None).Length - 1);
            OfficeLayout presentation = Assert.IsType<OfficeLayout>(pptx.OfficeLayout);
            Assert.Equal("presentation", presentation.LayoutKind);
            Assert.Equal(1, presentation.RepresentedPageCount);
            Assert.Equal(1, presentation.TotalPageCount);
            Assert.Equal(100, presentation.PageLimit);
            Assert.Equal("ParserHost PPTX marker", Assert.Single(presentation.Pages).Title);
            OfficeLayoutItem title = Assert.Single(presentation.Pages[0].Items);
            Assert.Equal((96, 48, 768, 96), (title.X, title.Y, title.Width, title.Height));
            Assert.Equal("ParserHost PPTX marker", Assert.Single(Assert.Single(title.Blocks!).Paragraph!.Runs).Text);

            PreviewReady pptm = await PreviewOfficeAsync(channel, pptmPath, timeout.Token);
            OfficeLayout macroPresentation = Assert.IsType<OfficeLayout>(pptm.OfficeLayout);
            Assert.Equal("presentation", macroPresentation.LayoutKind);
            Assert.Equal("ParserHost PPTX marker", Assert.Single(macroPresentation.Pages).Title);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Office_hero_raster_uses_a_released_shared_section()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-office.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-logical.docx");
        using (var archive = ZipFile.Open(sourcePath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "word/document.xml",
                "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>Office HANDLE hero marker</w:t></w:r></w:p></w:body></w:document>");
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAYAAADED76LAAAAEklEQVR4nGP4z8DwHx9mGBkKAMLXf4EvceABAAAAAElFTkSuQmCC");
            using Stream stream = archive.CreateEntry("word/media/image1.png").Open();
            stream.Write(png);
        }

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string previewRequestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".docx", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "office",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(previewRequestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();
            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Contains("Office HANDLE hero marker", ready.TextContent);
            Assert.False(Directory.Exists(Path.Combine(
                GetWritableRoot(host), "parser-input", "input-" + previewRequestId)));
            Assert.False(TryOverwriteFile(sourcePath, "replacement"));

            string missingParentId = Guid.NewGuid().ToString("n");
            await channel.SendAsync(new HeroRasterExtract(missingParentId, sourcePath, "office")
            {
                ParentPreviewRequestId = Guid.NewGuid().ToString("n"),
            }, timeout.Token);
            PreviewError parentError = Assert.IsType<PreviewError>(await channel.ReceiveAsync(timeout.Token));
            Assert.Contains("parent", parentError.Message, StringComparison.OrdinalIgnoreCase);

            string requestId = Guid.NewGuid().ToString("n");
            await channel.SendAsync(new HeroRasterExtract(requestId, "", "office")
            {
                ParentPreviewRequestId = previewRequestId,
            }, timeout.Token);
            ControlMessage? heroResponse = await channel.ReceiveAsync(timeout.Token);
            PreviewError? heroError = heroResponse as PreviewError;
            Assert.Null(heroError);
            HeroRasterExtracted extracted = Assert.IsType<HeroRasterExtracted>(heroResponse);
            Assert.Equal(8, extracted.Width);
            Assert.Equal(8, extracted.Height);
            using SharedSectionView heroView = SharedSectionView.DuplicateAndMapReadOnly(
                host.SafeHandle,
                extracted.SectionHandle,
                checked((int)extracted.PacketLength));
            Assert.Equal(8, BitConverter.ToInt32(heroView.Bytes[..4]));
            Assert.Equal(8, BitConverter.ToInt32(heroView.Bytes[4..8]));
            Assert.Equal(8 + 8 * 8 * 4, heroView.Length);
            Assert.False(Directory.Exists(Path.Combine(GetWritableRoot(host), "parser-raster")));

            await channel.SendAsync(new HeroRasterExtractClose(requestId), timeout.Token);
            await WaitUntilAsync(
                () => !CanDuplicateSection(host, extracted.SectionHandle, heroView.Length),
                timeout.Token);
            Assert.Equal(8, BitConverter.ToInt32(heroView.Bytes[..4]));
            await channel.SendAsync(new PreviewClose(previewRequestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Package_hero_raster_uses_a_released_shared_section()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-package.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-logical.apk");
        using (var archive = ZipFile.Open(sourcePath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "AndroidManifest.xml",
                "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\"><application android:icon=\"@mipmap/product_mark\"/></manifest>");
            WriteEntry(archive, "res/mipmap-anydpi-v26/product_mark.xml",
                "<adaptive-icon xmlns:android=\"http://schemas.android.com/apk/res/android\"><background android:drawable=\"#224466\"/><foreground android:drawable=\"@drawable/product_foreground\"/></adaptive-icon>");
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAYAAAAf8/9hAAAAGUlEQVR42mP4z8DwnxLMMGrAqAGjBgwXAwAwxP4QisZM5QAAAABJRU5ErkJggg==");
            using Stream stream = archive.CreateEntry("res/drawable-xxxhdpi/product_foreground.png").Open();
            stream.Write(png);
        }

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string previewRequestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".apk", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "package",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(previewRequestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();
            PreviewReady preview = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal("package", preview.Kind);
            Assert.False(Directory.Exists(Path.Combine(
                GetWritableRoot(host), "parser-input", "input-" + previewRequestId)));
            Assert.False(TryOverwriteFile(sourcePath, "replacement"));

            string invalidRequestId = Guid.NewGuid().ToString("n");
            await channel.SendAsync(new HeroRasterExtract(invalidRequestId, sourcePath, "package")
            {
                ParentPreviewRequestId = Guid.NewGuid().ToString("n"),
            }, timeout.Token);
            Assert.IsType<PreviewError>(await channel.ReceiveAsync(timeout.Token));

            string requestId = Guid.NewGuid().ToString("n");
            await channel.SendAsync(new HeroRasterExtract(requestId, "", "package")
            {
                ParentPreviewRequestId = previewRequestId,
            }, timeout.Token);
            HeroRasterExtracted extracted = Assert.IsType<HeroRasterExtracted>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(512, extracted.Width);
            Assert.Equal(512, extracted.Height);
            using SharedSectionView heroView = SharedSectionView.DuplicateAndMapReadOnly(
                host.SafeHandle,
                extracted.SectionHandle,
                checked((int)extracted.PacketLength));
            Assert.Equal(512, BitConverter.ToInt32(heroView.Bytes[..4]));
            Assert.Equal(512, BitConverter.ToInt32(heroView.Bytes[4..8]));
            Assert.Equal(8 + 512 * 512 * 4, heroView.Length);
            Assert.False(Directory.Exists(Path.Combine(GetWritableRoot(host), "parser-raster")));

            await channel.SendAsync(new HeroRasterExtractClose(requestId), timeout.Token);
            await WaitUntilAsync(
                () => !CanDuplicateSection(host, extracted.SectionHandle, heroView.Length),
                timeout.Token);
            Assert.Equal(512, BitConverter.ToInt32(heroView.Bytes[..4]));
            await channel.SendAsync(new PreviewClose(previewRequestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Font_letters_come_from_the_retained_file_only()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-font.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-logical.ttf");
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf"), sourcePath);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string previewRequestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".ttf", [0, 1, 0, 0]) { Kind = "font", Size = pinned.Length };
            await channel.SendAsync(
                new PreviewOpenHandle(previewRequestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();
            PreviewReady preview = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(("font", "Arial", true), (preview.Kind, preview.Card!.Name, preview.Card.LetterSample));

            // A width without bounds, a parent that is not there, a path, and the wrong kind of picture.
            foreach (HeroRasterExtract refused in (HeroRasterExtract[])
            [
                new(Guid.NewGuid().ToString("n"), "", "font") { ParentPreviewRequestId = previewRequestId },
                new(Guid.NewGuid().ToString("n"), "", "font")
                {
                    ParentPreviewRequestId = previewRequestId,
                    TargetWidth = NativeAbi.MaxFontSampleWidth + 1,
                },
                new(Guid.NewGuid().ToString("n"), sourcePath, "font")
                {
                    ParentPreviewRequestId = Guid.NewGuid().ToString("n"),
                    TargetWidth = 640,
                },
                new(Guid.NewGuid().ToString("n"), sourcePath, "font") { TargetWidth = 640 },
                new(Guid.NewGuid().ToString("n"), "", "package") { ParentPreviewRequestId = previewRequestId },
            ])
            {
                await channel.SendAsync(refused, timeout.Token);
                Assert.Equal(
                    refused.RequestId,
                    Assert.IsType<PreviewError>(await channel.ReceiveAsync(timeout.Token)).RequestId);
            }

            string requestId = Guid.NewGuid().ToString("n");
            await channel.SendAsync(new HeroRasterExtract(requestId, "", "font")
            {
                ParentPreviewRequestId = previewRequestId,
                TargetWidth = 800,
            }, timeout.Token);
            HeroRasterExtracted letters = Assert.IsType<HeroRasterExtracted>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(800, letters.Width);
            Assert.InRange(letters.Height, 200, 600);
            using (SharedSectionView view = SharedSectionView.DuplicateAndMapReadOnly(
                host.SafeHandle, letters.SectionHandle, checked((int)letters.PacketLength)))
            {
                Assert.Equal(8 + letters.Width * letters.Height * 4, view.Length);
                Assert.True(view.Bytes[8..].IndexOfAnyExcept((byte)0) >= 0);
            }
            await channel.SendAsync(new HeroRasterExtractClose(requestId), timeout.Token);

            Assert.False(TryOverwriteFile(sourcePath, "retained"));
            await channel.SendAsync(new PreviewClose(previewRequestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Repeated_parent_bound_package_heroes_release_leases_handles_and_sections()
    {
        const int cycleCount = 32;
        const int handleGrowthBudget = 12;
        const int expectedPacketLength = 8 + 512 * 512 * 4;
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string sourcePath = Path.Combine(tempDirectory, "physical-cycle-package.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-cycle-package.apk");
        using (var archive = ZipFile.Open(sourcePath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "AndroidManifest.xml",
                "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\"><application android:icon=\"@mipmap/product_mark\"/></manifest>");
            WriteEntry(archive, "res/mipmap-anydpi-v26/product_mark.xml",
                "<adaptive-icon xmlns:android=\"http://schemas.android.com/apk/res/android\"><background android:drawable=\"#224466\"/><foreground android:drawable=\"@drawable/product_foreground\"/></adaptive-icon>");
            byte[] png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAYAAAAf8/9hAAAAGUlEQVR42mP4z8DwnxLMMGrAqAGjBgwXAwAwxP4QisZM5QAAAABJRU5ErkJggg==");
            using Stream stream = archive.CreateEntry("res/drawable-xxxhdpi/product_foreground.png").Open();
            stream.Write(png);
        }

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string previewRequestId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var probe = new FileProbe(logicalPath, ".apk", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "package",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(previewRequestId, hostHandle, pinned.Length, logicalPath, probe),
                timeout.Token);
            pinned.Handle.Dispose();
            Assert.Equal("package", Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token)).Kind);
            Assert.False(TryOverwriteFile(sourcePath, "parent must remain retained"));

            string legacyRasterRoot = Path.Combine(GetWritableRoot(host), "parser-raster");
            Assert.False(Directory.Exists(legacyRasterRoot));
            host.Refresh();
            int baselineHandles = host.HandleCount;
            int peakHandles = baselineHandles;
            for (int cycle = 0; cycle < cycleCount; cycle++)
            {
                string requestId = Guid.NewGuid().ToString("n");
                await channel.SendAsync(new HeroRasterExtract(requestId, "", "package")
                {
                    ParentPreviewRequestId = previewRequestId,
                }, timeout.Token);
                HeroRasterExtracted extracted =
                    Assert.IsType<HeroRasterExtracted>(await channel.ReceiveAsync(timeout.Token));
                Assert.Equal((512, 512, (long)expectedPacketLength),
                    (extracted.Width, extracted.Height, extracted.PacketLength));
                using (SharedSectionView heroView = SharedSectionView.DuplicateAndMapReadOnly(
                    host.SafeHandle,
                    extracted.SectionHandle,
                    checked((int)extracted.PacketLength)))
                {
                    Assert.Equal(512, BitConverter.ToInt32(heroView.Bytes[..4]));
                    Assert.Equal(512, BitConverter.ToInt32(heroView.Bytes[4..8]));
                    await channel.SendAsync(new HeroRasterExtractClose(requestId), timeout.Token);
                    await WaitUntilAsync(
                        () => !CanDuplicateSection(host, extracted.SectionHandle, heroView.Length),
                        timeout.Token);
                    Assert.Equal(512, BitConverter.ToInt32(heroView.Bytes[..4]));
                }

                host.Refresh();
                peakHandles = Math.Max(peakHandles, host.HandleCount);
            }

            Assert.InRange(peakHandles, 1, baselineHandles + handleGrowthBudget);
            Assert.False(Directory.Exists(legacyRasterRoot));
            Assert.False(File.Exists(logicalPath));
            Assert.False(TryOverwriteFile(sourcePath, "parent still retained"));
            await channel.SendAsync(new PreviewClose(previewRequestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Pipe_disconnect_removes_unclosed_handoffs()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string zipPath = Path.Combine(tempDirectory, "handoffs.zip");
        const string entryName = "entry.txt";
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, entryName, "handoff");
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAYAAADED76LAAAAEklEQVR4nGP4z8DwHx9mGBkKAMLXf4EvceABAAAAAElFTkSuQmCC");
            using Stream stream = archive.CreateEntry("word/media/image1.png").Open();
            stream.Write(png);
        }
        string docxPath = Path.ChangeExtension(zipPath, ".docx");
        File.Copy(zipPath, docxPath);

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        FileStream? archiveOutput = null;
        SharedSectionView? rasterView = null;
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string archiveId = Guid.NewGuid().ToString("n");
            var output = CreateArchiveOutput(tempDirectory, archiveId);
            using FileStream outputWriter = output.Writer;
            long remoteOutputHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                outputWriter.SafeFileHandle,
                host.SafeHandle);
            await channel.SendAsync(new ArchiveEntryExtract(
                archiveId,
                zipPath,
                entryName,
                remoteOutputHandle,
                NativeAbi.MaxArchiveEntryOutputBytes), timeout.Token);
            ArchiveEntryExtracted archive = Assert.IsType<ArchiveEntryExtracted>(await channel.ReceiveAsync(timeout.Token));
            AssertArchiveOutputResponse(archive, archiveId, entryName);
            archiveOutput = await WaitForArchiveOutputReaderAsync(
                outputWriter,
                output.Path,
                timeout.Token);
            Assert.Equal(archive.FileLength, archiveOutput.Length);
            Assert.Empty(EnumerateExtractionRoots(
                Path.Combine(GetWritableRoot(host), "archive-preview")));
            string officePreviewId = Guid.NewGuid().ToString("n");
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(docxPath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            var officeProbe = new FileProbe(docxPath, ".docx", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "office",
                Size = pinned.Length,
            };
            await channel.SendAsync(
                new PreviewOpenHandle(officePreviewId, hostHandle, pinned.Length, docxPath, officeProbe),
                timeout.Token);
            pinned.Handle.Dispose();
            Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));

            string rasterId = Guid.NewGuid().ToString("n");
            await channel.SendAsync(new HeroRasterExtract(rasterId, "", "office")
            {
                ParentPreviewRequestId = officePreviewId,
            }, timeout.Token);
            HeroRasterExtracted raster = Assert.IsType<HeroRasterExtracted>(await channel.ReceiveAsync(timeout.Token));
            rasterView = SharedSectionView.DuplicateAndMapReadOnly(
                host.SafeHandle,
                raster.SectionHandle,
                checked((int)raster.PacketLength));
            Assert.True(archiveOutput.CanRead);
            Assert.Equal(raster.Width, BitConverter.ToInt32(rasterView.Bytes[..4]));
            Assert.False(Directory.Exists(Path.Combine(GetWritableRoot(host), "parser-raster")));

            channel.Dispose();
            pipe.Dispose();
            await host.WaitForExitAsync(timeout.Token);
            archiveOutput.Position = 0;
            using (var archiveReader = new StreamReader(archiveOutput, leaveOpen: true))
                Assert.Equal("handoff", await archiveReader.ReadToEndAsync(timeout.Token));
            Assert.Equal(raster.Width, BitConverter.ToInt32(rasterView.Bytes[..4]));
        }
        finally
        {
            archiveOutput?.Dispose();
            rasterView?.Dispose();
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Closing_inflight_archive_extract_suppresses_response_and_releases_output_handle()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDirectory);
        string zipPath = Path.Combine(tempDirectory, "cancel.zip");
        string entryName = "cancel-" + Guid.NewGuid().ToString("n") + ".bin";
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        using (Stream output = archive.CreateEntry(entryName, CompressionLevel.NoCompression).Open())
        {
            byte[] block = new byte[64 * 1024];
            RandomNumberGenerator.Fill(block);
            for (int i = 0; i < 128; i++)
                output.Write(block);
        }

        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        string extractionRoot = Path.Combine(GetWritableRoot(host), "archive-preview");
        Assert.Empty(EnumerateExtractionRoots(extractionRoot));
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<ParserReady>(await channel.ReceiveAsync(timeout.Token));

            string canceledId = Guid.NewGuid().ToString("n");
            var output = CreateArchiveOutput(tempDirectory, canceledId);
            using FileStream outputWriter = output.Writer;
            long remoteOutputHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                outputWriter.SafeFileHandle,
                host.SafeHandle);
            await channel.SendAsync(new ArchiveEntryExtract(
                canceledId,
                zipPath,
                entryName,
                remoteOutputHandle,
                NativeAbi.MaxArchiveEntryOutputBytes), timeout.Token);
            await channel.SendAsync(new ArchiveEntryExtractClose(canceledId), timeout.Token);
            using FileStream canceledOutput = await WaitForArchiveOutputReaderAsync(
                outputWriter,
                output.Path,
                timeout.Token);
            Assert.InRange(
                canceledOutput.Length,
                0,
                NativeAbi.MaxArchiveEntryOutputBytes);

            string previewId = Guid.NewGuid().ToString("n");
            var probe = new FileProbe(zipPath, ".zip", [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "archive",
                Size = new FileInfo(zipPath).Length,
            };
            await channel.SendAsync(new PreviewOpen(previewId, zipPath, probe), timeout.Token);
            PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(previewId, ready.RequestId);

            Assert.Empty(EnumerateExtractionRoots(extractionRoot));
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    private static Process StartHost(string pipeName, string token)
    {
        string hostPath = Path.Combine(AppContext.BaseDirectory, "ParserHost", "QuickLook.Next.ParserHost.exe");
        string writableRoot = Path.Combine(Path.GetTempPath(), "QuickLookNextParserHostTests", "host-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(writableRoot);
        foreach (string child in new[] { "logs", "archive-preview" })
            Directory.CreateDirectory(Path.Combine(writableRoot, child));
        try
        {
            return Process.Start(new ProcessStartInfo(hostPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--pipe", pipeName, "--session-token", token, "--writable-root", writableRoot },
            }) ?? throw new InvalidOperationException("ParserHost did not start");
        }
        catch
        {
            try { Directory.Delete(writableRoot, recursive: true); } catch { }
            throw;
        }
    }

    private static async Task AssertRejectedAsync(Func<PipeChannel, string, CancellationToken, Task> send)
    {
        string pipeName = $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = StartHost(pipeName, token);
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await send(channel, token, timeout.Token);
            Assert.Null(await channel.ReceiveAsync(timeout.Token));
            await host.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
            await StopHostAsync(host);
        }
    }

    private static async Task StopHostAsync(Process host, string? writableRoot = null)
    {
        writableRoot ??= GetWritableRoot(host);
        try { await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch { try { host.Kill(entireProcessTree: true); } catch { } }
        try { await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        try { Directory.Delete(writableRoot, recursive: true); } catch { }
    }

    private static string GetWritableRoot(Process host)
    {
        IList<string> arguments = host.StartInfo.ArgumentList;
        int index = arguments.IndexOf("--writable-root");
        return index >= 0 && index + 1 < arguments.Count
            ? arguments[index + 1]
            : throw new InvalidOperationException("ParserHost writable root was not configured");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
            await Task.Delay(25, cancellationToken);
    }

    private static async Task WaitForDuplicateHandleReleaseAsync(
        PipeChannel channel,
        string requestId,
        bool previewReadyReceived,
        Func<bool> releaseCondition,
        CancellationToken cancellationToken)
    {
        if (previewReadyReceived)
        {
            await WaitUntilAsync(releaseCondition, cancellationToken);
            return;
        }

        // The duplicate error can win the serialized pipe write before a large in-flight Ready. Keep one
        // optional receive active so pipe backpressure cannot prevent the first worker from reaching its
        // HANDLE-disposing finally block. No further receives occur after this helper, so cancellation
        // cannot affect a later line-delimited frame.
        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<ControlMessage?> optionalReady = channel.ReceiveAsync(drainCts.Token);
        try
        {
            await WaitUntilAsync(releaseCondition, cancellationToken);
        }
        finally
        {
            drainCts.Cancel();
            try
            {
                if (await optionalReady is { } trailing)
                {
                    PreviewReady ready = Assert.IsType<PreviewReady>(trailing);
                    Assert.Equal(requestId, ready.RequestId);
                }
            }
            catch (OperationCanceledException) when (drainCts.IsCancellationRequested)
            {
            }
        }
    }

    private static (string Path, FileStream Writer) CreateArchiveOutput(
        string directory,
        string requestId)
    {
        string path = Path.Combine(directory, $"archive-output-{requestId}.bin");
        var writer = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(0, writer.Length);
        return (path, writer);
    }

    private static async Task<FileStream> WaitForArchiveOutputReaderAsync(
        FileStream writer,
        string path,
        CancellationToken cancellationToken)
    {
        writer.Dispose();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Excluding FILE_SHARE_WRITE makes this open succeed only after ParserHost closes
                // every writable duplicate adopted from ArchiveEntryExtract.
                return new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
            }
            catch (IOException)
            {
                await Task.Delay(25, cancellationToken);
            }
        }
    }

    private static void AssertArchiveOutputResponse(
        ArchiveEntryExtracted response,
        string requestId,
        string logicalName)
    {
        Assert.Equal(requestId, response.RequestId);
        Assert.Equal(logicalName, response.LogicalName);
        Assert.InRange(response.FileLength, 0, NativeAbi.MaxArchiveEntryOutputBytes);
        Assert.DoesNotContain(
            "\"fileHandle\"",
            ProtocolJson.Serialize(response),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanDuplicateSection(Process host, long remoteHandle, int length)
    {
        try
        {
            using SharedSectionView view = SharedSectionView.DuplicateAndMapReadOnly(
                host.SafeHandle,
                remoteHandle,
                length);
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool TryOverwriteFile(string path, string contents)
    {
        try
        {
            File.WriteAllText(path, contents);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static byte[] CreateMinimalPe()
    {
        byte[] bytes = new byte[512];
        "MZ"u8.CopyTo(bytes);
        BitConverter.GetBytes(0x80u).CopyTo(bytes, 0x3C);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(0x80));
        const int coff = 0x84;
        BitConverter.GetBytes((ushort)0x8664).CopyTo(bytes, coff);
        BitConverter.GetBytes(0x6543_2100u).CopyTo(bytes, coff + 4);
        BitConverter.GetBytes((ushort)0x70).CopyTo(bytes, coff + 16);
        BitConverter.GetBytes((ushort)0x0022).CopyTo(bytes, coff + 18);
        int optional = coff + 20;
        BitConverter.GetBytes((ushort)0x20B).CopyTo(bytes, optional);
        BitConverter.GetBytes(0x1234u).CopyTo(bytes, optional + 16);
        BitConverter.GetBytes(0x1400_0000UL).CopyTo(bytes, optional + 24);
        BitConverter.GetBytes(0x1000u).CopyTo(bytes, optional + 32);
        BitConverter.GetBytes(0x200u).CopyTo(bytes, optional + 36);
        BitConverter.GetBytes(0x5000u).CopyTo(bytes, optional + 56);
        BitConverter.GetBytes((ushort)3).CopyTo(bytes, optional + 68);
        return bytes;
    }

    private static byte[] CreateMinimalSqliteDatabase(uint userVersion)
    {
        byte[] database = new byte[512];
        "SQLite format 3\0"u8.CopyTo(database);
        BinaryPrimitives.WriteUInt16BigEndian(database.AsSpan(16, 2), 512);
        database[18] = 2;
        database[19] = 2;
        database[21] = 64;
        database[22] = 32;
        database[23] = 32;
        BinaryPrimitives.WriteUInt32BigEndian(database.AsSpan(24, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(database.AsSpan(28, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(database.AsSpan(40, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(database.AsSpan(44, 4), 4);
        BinaryPrimitives.WriteUInt32BigEndian(database.AsSpan(56, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(database.AsSpan(60, 4), userVersion);
        BinaryPrimitives.WriteUInt32BigEndian(database.AsSpan(92, 4), 1);
        database[100] = 0x0D;
        BinaryPrimitives.WriteUInt16BigEndian(database.AsSpan(105, 2), 512);
        return database;
    }

    private static byte[] CreateSqliteWal(
        byte[] page,
        uint committedPages,
        bool bigEndianChecksum = false)
    {
        Assert.Equal(512, page.Length);
        byte[] wal = new byte[32 + 24 + page.Length];
        uint magic = bigEndianChecksum ? 0x377F0683u : 0x377F0682u;
        BinaryPrimitives.WriteUInt32BigEndian(wal.AsSpan(0, 4), magic);
        BinaryPrimitives.WriteUInt32BigEndian(wal.AsSpan(4, 4), 3_007_000);
        BinaryPrimitives.WriteUInt32BigEndian(wal.AsSpan(8, 4), (uint)page.Length);
        BinaryPrimitives.WriteUInt32BigEndian(wal.AsSpan(12, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(wal.AsSpan(16, 4), 0x1122_3344);
        BinaryPrimitives.WriteUInt32BigEndian(wal.AsSpan(20, 4), 0x5566_7788);
        (uint sum0, uint sum1) = SqliteWalChecksum(
            wal.AsSpan(0, 24),
            bigEndianChecksum,
            0,
            0);
        BinaryPrimitives.WriteUInt32BigEndian(wal.AsSpan(24, 4), sum0);
        BinaryPrimitives.WriteUInt32BigEndian(wal.AsSpan(28, 4), sum1);

        Span<byte> frame = wal.AsSpan(32);
        BinaryPrimitives.WriteUInt32BigEndian(frame[..4], 1);
        BinaryPrimitives.WriteUInt32BigEndian(frame.Slice(4, 4), committedPages);
        BinaryPrimitives.WriteUInt32BigEndian(frame.Slice(8, 4), 0x1122_3344);
        BinaryPrimitives.WriteUInt32BigEndian(frame.Slice(12, 4), 0x5566_7788);
        page.CopyTo(frame[24..]);
        (sum0, sum1) = SqliteWalChecksum(
            frame[..8],
            bigEndianChecksum,
            sum0,
            sum1);
        (sum0, sum1) = SqliteWalChecksum(
            frame[24..],
            bigEndianChecksum,
            sum0,
            sum1);
        BinaryPrimitives.WriteUInt32BigEndian(frame.Slice(16, 4), sum0);
        BinaryPrimitives.WriteUInt32BigEndian(frame.Slice(20, 4), sum1);
        return wal;
    }

    private static (uint Sum0, uint Sum1) SqliteWalChecksum(
        ReadOnlySpan<byte> bytes,
        bool bigEndian,
        uint sum0,
        uint sum1)
    {
        Assert.Equal(0, bytes.Length % 8);
        for (int offset = 0; offset < bytes.Length; offset += 8)
        {
            uint first = bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
            uint second = bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset + 4, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 4, 4));
            unchecked
            {
                sum0 += first + sum1;
                sum1 += second + sum0;
            }
        }
        return (sum0, sum1);
    }

    private static void WriteEntry(ZipArchive archive, string name, string contents)
    {
        using StreamWriter writer = new(archive.CreateEntry(name).Open());
        writer.Write(contents);
    }

    private static async Task<PreviewReady> PreviewOfficeAsync(PipeChannel channel, string path, CancellationToken cancellationToken)
    {
        string requestId = Guid.NewGuid().ToString("n");
        var probe = new FileProbe(path, Path.GetExtension(path), [0x50, 0x4B, 0x03, 0x04])
        {
            Kind = "office",
            Size = new FileInfo(path).Length,
        };
        await channel.SendAsync(new PreviewOpen(requestId, path, probe), cancellationToken);
        PreviewReady ready = Assert.IsType<PreviewReady>(await channel.ReceiveAsync(cancellationToken));
        Assert.Equal(requestId, ready.RequestId);
        return ready;
    }

    private static HashSet<string> EnumerateExtractionRoots(string root)
        => Directory.Exists(root)
            ? Directory.EnumerateDirectories(root, "extract-*").ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
}
