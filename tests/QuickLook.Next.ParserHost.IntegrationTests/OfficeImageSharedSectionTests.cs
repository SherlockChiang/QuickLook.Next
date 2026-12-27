using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.ParserHost.IntegrationTests;

[Collection("ParserHost integration")]
public sealed class OfficeImageSharedSectionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly byte[] TestPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAYAAADED76LAAAAEklEQVR4nGP4z8DwHx9mGBkKAMLXf4EvceABAAAAAElFTkSuQmCC");

    [Fact]
    public async Task Published_office_image_ref_opens_bounded_section_and_fail_closed_requests_are_rejected()
    {
        string tempDirectory = CreateTempDirectory();
        string sourcePath = Path.Combine(tempDirectory, "physical-office.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-logical.docx");
        CreateDocxWithImage(sourcePath);

        await using ParserHostTestSession session = await ParserHostTestSession.StartAsync(Timeout);
        try
        {
            (string previewRequestId, PreviewReady preview) =
                await OpenOfficeHandleAsync(session, sourcePath, logicalPath);
            OfficeLayoutItem image = GetOnlyImage(preview);
            Assert.Equal("word/media/image1.png", image.ImageRef);
            Assert.Equal(TestPng.Length, image.ImageByteLength);
            Assert.Null(image.ImageBase64);
            Assert.False(File.Exists(logicalPath));
            Assert.False(TryOverwriteFile(sourcePath, "the retained source must stay pinned"));

            await AssertOfficeImageRejectedAsync(
                session,
                new OfficeImageOpen(
                    NewRequestId(),
                    NewRequestId(),
                    image.ImageRef!,
                    64,
                    64));
            await AssertOfficeImageRejectedAsync(
                session,
                new OfficeImageOpen(
                    NewRequestId(),
                    previewRequestId,
                    "word/media/not-published.png",
                    64,
                    64));
            await AssertOfficeImageRejectedAsync(
                session,
                new OfficeImageOpen(
                    NewRequestId(),
                    previewRequestId,
                    "word/media/../image1.png",
                    64,
                    64));
            await AssertOfficeImageRejectedAsync(
                session,
                new OfficeImageOpen(
                    NewRequestId(),
                    previewRequestId,
                    image.ImageRef!,
                    NativeAbi.MaxOfficeImageDimension + 1u,
                    64));

            const uint targetWidth = 6;
            const uint targetHeight = 7;
            string imageRequestId = NewRequestId();
            await session.Channel.SendAsync(
                new OfficeImageOpen(
                    imageRequestId,
                    previewRequestId,
                    image.ImageRef!,
                    targetWidth,
                    targetHeight),
                session.Token);
            OfficeImageReady ready =
                Assert.IsType<OfficeImageReady>(await session.Channel.ReceiveAsync(session.Token));
            Assert.Equal(imageRequestId, ready.RequestId);
            Assert.InRange(ready.Width, 1, (int)targetWidth);
            Assert.InRange(ready.Height, 1, (int)targetHeight);
            Assert.Equal(8L + (long)ready.Width * ready.Height * 4, ready.PacketLength);
            Assert.InRange(ready.PacketLength, 12, NativeAbi.MaxOfficeImagePacketBytes);

            using SharedSectionView view = SharedSectionView.DuplicateAndMapReadOnly(
                session.Host.SafeHandle,
                ready.SectionHandle,
                checked((int)ready.PacketLength));
            Assert.Equal(ready.Width, BitConverter.ToInt32(view.Bytes[..4]));
            Assert.Equal(ready.Height, BitConverter.ToInt32(view.Bytes[4..8]));
            Assert.Contains(view.Bytes[8..].ToArray(), static value => value != 0);

            await session.Channel.SendAsync(new OfficeImageClose(imageRequestId), session.Token);
            await WaitUntilAsync(
                () => !CanDuplicateSection(
                    session.Host,
                    ready.SectionHandle,
                    checked((int)ready.PacketLength)),
                session.Token);
            Assert.Equal(ready.Width, BitConverter.ToInt32(view.Bytes[..4]));

            await session.Channel.SendAsync(new PreviewClose(previewRequestId), session.Token);
            await WaitUntilAsync(
                () => TryOverwriteFile(sourcePath, "released after parent close"),
                session.Token);
            await AssertOfficeImageRejectedAsync(
                session,
                new OfficeImageOpen(
                    NewRequestId(),
                    previewRequestId,
                    image.ImageRef!,
                    64,
                    64));

            AssertNoOfficeImageTempArtifacts(session.WritableRoot);
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public async Task Later_office_pages_and_their_pictures_come_from_the_retained_source()
    {
        string tempDirectory = CreateTempDirectory();
        string sourcePath = Path.Combine(tempDirectory, "physical-pages.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-pages.docx");
        CreateDocxWithPages(sourcePath, pageCount: 40, picturePage: 30);

        await using ParserHostTestSession session = await ParserHostTestSession.StartAsync(Timeout);
        try
        {
            (string previewRequestId, PreviewReady preview) =
                await OpenOfficeHandleAsync(session, sourcePath, logicalPath);
            OfficeLayout first = Assert.IsType<OfficeLayout>(preview.OfficeLayout);
            Assert.Equal(Enumerable.Range(1, 16), first.Pages.Select(static page => page.Index));
            Assert.Equal(40, first.RepresentedPageCount);
            Assert.Equal(40, first.TotalPageCount);
            Assert.False(first.TotalIsEstimate);

            // Nobody has been told about the picture on page 30 yet.
            await AssertOfficeImageRejectedAsync(
                session,
                new OfficeImageOpen(NewRequestId(), previewRequestId, "word/media/image1.png", 64, 64));

            OfficeLayout later = await OpenOfficePagesAsync(session, previewRequestId, 17, 16);
            Assert.Equal(Enumerable.Range(17, 16), later.Pages.Select(static page => page.Index));
            Assert.Equal(40, later.RepresentedPageCount);
            OfficeLayoutItem image = Assert.Single(
                OfficeLayoutItems.Enumerate(later),
                static item => item.ImageRef is not null);
            string imageRequestId = NewRequestId();
            await session.Channel.SendAsync(
                new OfficeImageOpen(imageRequestId, previewRequestId, image.ImageRef!, 64, 64),
                session.Token);
            Assert.Equal(
                imageRequestId,
                Assert.IsType<OfficeImageReady>(await session.Channel.ReceiveAsync(session.Token)).RequestId);
            await session.Channel.SendAsync(new OfficeImageClose(imageRequestId), session.Token);

            Assert.Equal(8, (await OpenOfficePagesAsync(session, previewRequestId, 33, 16)).Pages.Length);
            OfficeLayout afterTheEnd = await OpenOfficePagesAsync(session, previewRequestId, 41, 16);
            Assert.Empty(afterTheEnd.Pages);
            Assert.Equal(40, afterTheEnd.RepresentedPageCount);

            await AssertOfficePagesRejectedAsync(session, new OfficePagesOpen(NewRequestId(), NewRequestId(), 17, 16));
            await AssertOfficePagesRejectedAsync(session, new OfficePagesOpen(NewRequestId(), previewRequestId, 0, 16));
            await AssertOfficePagesRejectedAsync(session, new OfficePagesOpen(NewRequestId(), previewRequestId, 17, 0));
            await AssertOfficePagesRejectedAsync(
                session,
                new OfficePagesOpen(NewRequestId(), previewRequestId, 17, NativeAbi.MaxOfficePagesPerRequest + 1));

            Assert.False(TryOverwriteFile(sourcePath, "the retained source must stay pinned"));
            await session.Channel.SendAsync(new PreviewClose(previewRequestId), session.Token);
            await AssertOfficePagesRejectedAsync(session, new OfficePagesOpen(NewRequestId(), previewRequestId, 17, 16));
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), session.Token);
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public async Task Stopped_office_page_requests_release_the_source_and_leave_the_host_usable()
    {
        string tempDirectory = CreateTempDirectory();
        string sourcePath = Path.Combine(tempDirectory, "physical-stop.bin");
        CreateDocxWithPages(sourcePath, pageCount: 3_000, picturePage: 30);

        await using ParserHostTestSession session = await ParserHostTestSession.StartAsync(Timeout);
        try
        {
            (string previewRequestId, PreviewReady preview) =
                await OpenOfficeHandleAsync(session, sourcePath, Path.Combine(tempDirectory, "missing-stop.docx"));
            Assert.True(preview.OfficeLayout!.TotalIsEstimate);

            // Dragging the scroll bar asks for pages and gives them up again.
            for (int page = 100; page < 2_900; page += 200)
            {
                string stopped = NewRequestId();
                await session.Channel.SendAsync(new OfficePagesOpen(stopped, previewRequestId, page, 16), session.Token);
                await session.Channel.SendAsync(new OfficePagesClose(stopped), session.Token);
                await Task.Delay(20, session.Token);
            }
            string wanted = NewRequestId();
            await session.Channel.SendAsync(new OfficePagesOpen(wanted, previewRequestId, 2_900, 16), session.Token);
            ControlMessage? response;
            do
                response = await session.Channel.ReceiveAsync(session.Token);
            while (response is OfficePagesReady early && early.RequestId != wanted);
            OfficeLayout wantedPages = Assert.IsType<OfficePagesReady>(response).Layout;
            Assert.Equal(2_900, wantedPages.Pages[0].Index);
            Assert.Equal(3_000, wantedPages.RepresentedPageCount);
            Assert.False(wantedPages.TotalIsEstimate);

            // Closing a preview also stops the pages that are still being laid out. The first request
            // of a preview reads the whole document. Its answer may still come first.
            (string closedId, _) =
                await OpenOfficeHandleAsync(session, sourcePath, Path.Combine(tempDirectory, "missing-stop.docx"));
            string late = NewRequestId();
            await session.Channel.SendAsync(new OfficePagesOpen(late, closedId, 1_000, 16), session.Token);
            await session.Channel.SendAsync(new PreviewClose(closedId), session.Token);
            string last = NewRequestId();
            await session.Channel.SendAsync(new OfficePagesOpen(last, closedId, 1_000, 16), session.Token);
            do
                response = await session.Channel.ReceiveAsync(session.Token);
            while (response is OfficePagesReady ready && ready.RequestId == late);
            Assert.Equal(last, Assert.IsType<PreviewError>(response).RequestId);
            await WaitUntilAsync(() => TryOverwriteFile(sourcePath, "released"), session.Token);
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public async Task Office_pages_stay_the_same_while_the_document_is_kept_between_requests()
    {
        string tempDirectory = CreateTempDirectory();
        string sourcePath = Path.Combine(tempDirectory, "physical-kept.bin");
        string shorterPath = Path.Combine(tempDirectory, "physical-shorter.bin");
        CreateDocxWithPages(sourcePath, pageCount: 600, picturePage: 300);
        CreateDocxWithPages(shorterPath, pageCount: 400, picturePage: 30);
        string logicalPath = Path.Combine(tempDirectory, "missing-kept.docx");

        await using ParserHostTestSession session = await ParserHostTestSession.StartAsync(Timeout);
        try
        {
            // Onwards, a jump, back again, to the end and to the start, first all in one preview.
            int[] firstPages = [17, 33, 290, 274, 585, 17];
            var kept = new List<string>();
            (string keptId, _) = await OpenOfficeHandleAsync(session, sourcePath, logicalPath);
            foreach (int first in firstPages)
                kept.Add(JsonSerializer.Serialize(await OpenOfficePagesAsync(session, keptId, first, 16)));

            // The next preview replaces that one, even with a file of the same name.
            (string shorterId, _) = await OpenOfficeHandleAsync(session, shorterPath, logicalPath);
            await AssertOfficePagesRejectedAsync(session, new OfficePagesOpen(NewRequestId(), keptId, 33, 16));
            OfficeLayout shorter = await OpenOfficePagesAsync(session, shorterId, 385, 16);
            Assert.Equal((400, 16), (shorter.RepresentedPageCount, shorter.Pages.Length));

            foreach ((int first, string answer) in firstPages.Zip(kept))
            {
                (string freshId, _) = await OpenOfficeHandleAsync(session, sourcePath, logicalPath);
                Assert.Equal(
                    JsonSerializer.Serialize(await OpenOfficePagesAsync(session, freshId, first, 16)),
                    answer);
            }
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public void Retained_office_source_keeps_one_document_open_until_it_ends()
    {
        string tempDirectory = CreateTempDirectory();
        string path = Path.Combine(tempDirectory, "retained.docx");
        File.WriteAllText(path, "retained source bytes");
        ulong previous = 0;
        // Far more previews than the native library keeps at once, so none may stay behind.
        for (int round = 0; round < 12; round++)
        {
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
            using var source = new RetainedPreviewSource(
                pinned.Handle,
                pinned.Length,
                "retained.docx",
                "office",
                RetainedPreviewFollowUps.OfficeHero | RetainedPreviewFollowUps.OfficePages);
            ulong OpenPages(RetainedPreviewFollowUps followUp)
            {
                Assert.True(source.TryAcquire(followUp, out RetainedPreviewSourceLease? lease));
                using (lease)
                    return lease!.OpenPages;
            }

            Assert.Equal(0ul, OpenPages(RetainedPreviewFollowUps.OfficeHero));
            ulong openPages = OpenPages(RetainedPreviewFollowUps.OfficePages);
            Assert.NotEqual(0ul, openPages);
            Assert.NotEqual(previous, openPages);
            Assert.Equal(openPages, OpenPages(RetainedPreviewFollowUps.OfficePages));
            previous = openPages;
        }
        TryDeleteDirectory(tempDirectory);
    }

    [Fact]
    public async Task Office_preview_that_sent_all_pages_accepts_no_page_requests()
    {
        string tempDirectory = CreateTempDirectory();
        string sourcePath = Path.Combine(tempDirectory, "physical-short.bin");
        CreateDocxWithImage(sourcePath);

        await using ParserHostTestSession session = await ParserHostTestSession.StartAsync(Timeout);
        try
        {
            (string previewRequestId, PreviewReady preview) =
                await OpenOfficeHandleAsync(session, sourcePath, Path.Combine(tempDirectory, "missing-short.docx"));
            Assert.Equal(preview.OfficeLayout!.Pages.Length, preview.OfficeLayout.RepresentedPageCount);
            await AssertOfficePagesRejectedAsync(session, new OfficePagesOpen(NewRequestId(), previewRequestId, 1, 1));
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public void Retained_office_source_only_grows_its_picture_list_with_consistent_bounded_entries()
    {
        string tempDirectory = CreateTempDirectory();
        string path = Path.Combine(tempDirectory, "retained.docx");
        File.WriteAllText(path, "retained source bytes");
        RetainedPreviewSource Open(RetainedPreviewFollowUps followUps)
        {
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
            return new RetainedPreviewSource(
                pinned.Handle,
                pinned.Length,
                "retained.docx",
                "office",
                followUps,
                new Dictionary<string, long> { ["word/media/a.png"] = 10 });
        }
        bool CanOpen(RetainedPreviewSource source, string imageRef)
        {
            bool acquired = source.TryAcquireOfficeLayoutImage(imageRef, out _, out RetainedPreviewSourceLease? lease);
            lease?.Dispose();
            return acquired;
        }

        var added = new Dictionary<string, long> { ["word/media/a.png"] = 10, ["word/media/b.png"] = 20 };
        using (RetainedPreviewSource source = Open(
            RetainedPreviewFollowUps.OfficeLayoutImage | RetainedPreviewFollowUps.OfficePages))
        {
            Assert.False(CanOpen(source, "word/media/b.png"));
            Assert.True(source.TryAddOfficeLayoutImages(added));
            Assert.True(CanOpen(source, "word/media/b.png"));

            // A picture that changed its size and a list without end are both refused as a whole.
            Assert.False(source.TryAddOfficeLayoutImages(
                new Dictionary<string, long> { ["word/media/c.png"] = 30, ["word/media/b.png"] = 21 }));
            Assert.False(CanOpen(source, "word/media/c.png"));
            Assert.False(source.TryAddOfficeLayoutImages(
                Enumerable.Range(0, 8_192).ToDictionary(static index => $"word/media/{index}.png", static _ => 1L)));
            Assert.False(CanOpen(source, "word/media/0.png"));

            source.Dispose();
            Assert.False(source.TryAddOfficeLayoutImages(added));
        }
        using (RetainedPreviewSource complete = Open(RetainedPreviewFollowUps.OfficeLayoutImage))
            Assert.False(complete.TryAddOfficeLayoutImages(added));
        TryDeleteDirectory(tempDirectory);
    }

    [Fact]
    public async Task Repeated_office_image_sections_release_leases_handles_and_temp_artifacts()
    {
        const int cycleCount = 32;
        const int handleGrowthBudget = 12;
        string tempDirectory = CreateTempDirectory();
        string sourcePath = Path.Combine(tempDirectory, "physical-office-cycle.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-cycle.docx");
        CreateDocxWithImage(sourcePath);

        await using ParserHostTestSession session =
            await ParserHostTestSession.StartAsync(TimeSpan.FromSeconds(45));
        try
        {
            (string previewRequestId, PreviewReady preview) =
                await OpenOfficeHandleAsync(session, sourcePath, logicalPath);
            OfficeLayoutItem image = GetOnlyImage(preview);
            Assert.False(TryOverwriteFile(sourcePath, "parent must remain retained"));

            int baselineHandles = 0;
            int peakHandles = 0;
            for (int cycle = 0; cycle <= cycleCount; cycle++)
            {
                string imageRequestId = NewRequestId();
                await session.Channel.SendAsync(
                    new OfficeImageOpen(
                        imageRequestId,
                        previewRequestId,
                        image.ImageRef!,
                        64,
                        64),
                    session.Token);
                OfficeImageReady ready =
                    Assert.IsType<OfficeImageReady>(await session.Channel.ReceiveAsync(session.Token));
                Assert.InRange(ready.Width, 1, 64);
                Assert.InRange(ready.Height, 1, 64);
                Assert.Equal(8L + (long)ready.Width * ready.Height * 4, ready.PacketLength);

                using (SharedSectionView view = SharedSectionView.DuplicateAndMapReadOnly(
                    session.Host.SafeHandle,
                    ready.SectionHandle,
                    checked((int)ready.PacketLength)))
                {
                    Assert.Equal(ready.Width, BitConverter.ToInt32(view.Bytes[..4]));
                    Assert.Equal(ready.Height, BitConverter.ToInt32(view.Bytes[4..8]));
                    await session.Channel.SendAsync(
                        new OfficeImageClose(imageRequestId),
                        session.Token);
                    await WaitUntilAsync(
                        () => !CanDuplicateSection(
                            session.Host,
                            ready.SectionHandle,
                            checked((int)ready.PacketLength)),
                        session.Token);
                    Assert.Equal(ready.Width, BitConverter.ToInt32(view.Bytes[..4]));
                }

                session.Host.Refresh();
                if (cycle == 0)
                {
                    baselineHandles = session.Host.HandleCount;
                    peakHandles = baselineHandles;
                }
                else
                {
                    peakHandles = Math.Max(peakHandles, session.Host.HandleCount);
                }
            }

            Assert.InRange(peakHandles, 1, baselineHandles + handleGrowthBudget);
            Assert.False(File.Exists(logicalPath));
            Assert.False(TryOverwriteFile(sourcePath, "parent still retained"));
            AssertNoOfficeImageTempArtifacts(session.WritableRoot);

            await session.Channel.SendAsync(new PreviewClose(previewRequestId), session.Token);
            await WaitUntilAsync(
                () => TryOverwriteFile(sourcePath, "released after cycles"),
                session.Token);
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public async Task Pipe_disconnect_releases_unclosed_office_image_section_and_parent_source()
    {
        string tempDirectory = CreateTempDirectory();
        string sourcePath = Path.Combine(tempDirectory, "physical-office-disconnect.bin");
        string logicalPath = Path.Combine(tempDirectory, "missing-disconnect.docx");
        CreateDocxWithImage(sourcePath);

        await using ParserHostTestSession session = await ParserHostTestSession.StartAsync(Timeout);
        SharedSectionView? localView = null;
        try
        {
            (string previewRequestId, PreviewReady preview) =
                await OpenOfficeHandleAsync(session, sourcePath, logicalPath);
            OfficeLayoutItem image = GetOnlyImage(preview);
            string imageRequestId = NewRequestId();
            await session.Channel.SendAsync(
                new OfficeImageOpen(
                    imageRequestId,
                    previewRequestId,
                    image.ImageRef!,
                    64,
                    64),
                session.Token);
            OfficeImageReady ready =
                Assert.IsType<OfficeImageReady>(await session.Channel.ReceiveAsync(session.Token));
            localView = SharedSectionView.DuplicateAndMapReadOnly(
                session.Host.SafeHandle,
                ready.SectionHandle,
                checked((int)ready.PacketLength));
            Assert.Equal(ready.Width, BitConverter.ToInt32(localView.Bytes[..4]));
            Assert.False(TryOverwriteFile(sourcePath, "still retained before disconnect"));

            await session.DisconnectAndWaitForExitAsync();

            Assert.True(session.Host.HasExited);
            Assert.Equal(ready.Width, BitConverter.ToInt32(localView.Bytes[..4]));
            await WaitUntilAsync(
                () => TryOverwriteFile(sourcePath, "released after disconnect"),
                CancellationToken.None,
                TimeSpan.FromSeconds(5));
            AssertNoOfficeImageTempArtifacts(session.WritableRoot);
        }
        finally
        {
            localView?.Dispose();
            TryDeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public async Task Oversized_slides_keep_a_bounded_excerpt_and_later_slides_remain_reachable()
    {
        string directory = CreateTempDirectory();
        try
        {
            string path = Path.Combine(directory, "slides.bin");
            static string Slide(string text) =>
                $"""<p:sld><p:cSld><p:spTree><p:sp><p:spPr><a:xfrm><a:off x="914400" y="457200"/><a:ext cx="7315200" cy="914400"/></a:xfrm></p:spPr><p:txBody>{text}</p:txBody></p:sp></p:spTree></p:cSld></p:sld>""";
            static string Paragraph(string text) => $"<a:p><a:r><a:t>{text}</a:t></a:r></a:p>";
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                string large = string.Concat(Enumerable.Repeat(Paragraph("Opening " + new string('x', 19_000)), 230));
                WriteEntry(archive, "ppt/slides/slide1.xml", Slide(large));
                WriteEntry(archive, "ppt/slides/slide2.xml", Slide(Paragraph("Ordinary slide")));
                // Small enough for native JSON, too large once the pipe escapes plus signs.
                string escaped = string.Concat(Enumerable.Repeat(Paragraph("预算 " + new string('+', 18_000)), 42));
                WriteEntry(archive, "ppt/slides/slide3.xml", Slide(escaped));
            }

            await using ParserHostTestSession session = await ParserHostTestSession.StartAsync(Timeout);
            var (id, ready) = await OpenOfficeHandleAsync(session, path, Path.Combine(directory, "missing.pptx"));
            OfficeLayout layout = Assert.IsType<OfficeLayout>(ready.OfficeLayout);
            Assert.Equal(3, layout.TotalPageCount);
            Assert.True(layout.Pages[0].Simplified);
            Assert.StartsWith("Opening", layout.Pages[0].Blocks![0].Paragraph!.Runs[0].Text);
            Assert.True(ProtocolJson.Serialize(ready).Length < PipeChannel.MaxControlLineChars);
            OfficeLayout next = await OpenOfficePagesAsync(session, id, 2, 2);
            Assert.False(Assert.Single(next.Pages).Simplified);
            OfficePage last = Assert.Single((await OpenOfficePagesAsync(session, id, 3, 1)).Pages);
            Assert.True(last.Simplified);
            Assert.StartsWith("预算", last.Blocks![0].Paragraph!.Runs[0].Text);
            await session.Channel.SendAsync(new PreviewClose(id), session.Token);
            await WaitUntilAsync(() => TryOverwriteFile(path, "released"), session.Token);
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    private static async Task<(string RequestId, PreviewReady Ready)> OpenOfficeHandleAsync(
        ParserHostTestSession session,
        string sourcePath,
        string logicalPath)
    {
        string requestId = NewRequestId();
        var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(sourcePath);
        try
        {
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                pinned.Handle,
                session.Host.SafeHandle);
            var probe = new FileProbe(logicalPath, Path.GetExtension(logicalPath), [0x50, 0x4B, 0x03, 0x04])
            {
                Kind = "office",
                Size = pinned.Length,
            };
            await session.Channel.SendAsync(
                new PreviewOpenHandle(
                    requestId,
                    hostHandle,
                    pinned.Length,
                    logicalPath,
                    probe),
                session.Token);
        }
        finally
        {
            pinned.Handle.Dispose();
        }

        ControlMessage? response = await session.Channel.ReceiveAsync(session.Token);
        Assert.False(
            response is PreviewError,
            response is PreviewError error ? error.Message : null);
        PreviewReady ready = Assert.IsType<PreviewReady>(response);
        Assert.Equal(requestId, ready.RequestId);
        Assert.Equal("office", ready.Kind);
        return (requestId, ready);
    }

    private static OfficeLayoutItem GetOnlyImage(PreviewReady preview)
    {
        OfficeLayout layout = Assert.IsType<OfficeLayout>(preview.OfficeLayout);
        return Assert.Single(
            OfficeLayoutItems.Enumerate(layout),
            static item => item.Kind.Equals(
                    "image",
                    StringComparison.OrdinalIgnoreCase));
    }

    private static async Task AssertOfficeImageRejectedAsync(
        ParserHostTestSession session,
        OfficeImageOpen request)
    {
        await session.Channel.SendAsync(request, session.Token);
        PreviewError error =
            Assert.IsType<PreviewError>(await session.Channel.ReceiveAsync(session.Token));
        Assert.Equal(request.RequestId, error.RequestId);
    }

    private static async Task<OfficeLayout> OpenOfficePagesAsync(
        ParserHostTestSession session,
        string previewRequestId,
        int firstPage,
        int pageCount)
    {
        string requestId = NewRequestId();
        await session.Channel.SendAsync(
            new OfficePagesOpen(requestId, previewRequestId, firstPage, pageCount), session.Token);
        OfficePagesReady ready = Assert.IsType<OfficePagesReady>(await session.Channel.ReceiveAsync(session.Token));
        Assert.Equal(requestId, ready.RequestId);
        Assert.True(OfficePagesJson.IsValid(ready.Layout, firstPage, pageCount));
        return ready.Layout;
    }

    private static async Task AssertOfficePagesRejectedAsync(
        ParserHostTestSession session,
        OfficePagesOpen request)
    {
        await session.Channel.SendAsync(request, session.Token);
        PreviewError error = Assert.IsType<PreviewError>(await session.Channel.ReceiveAsync(session.Token));
        Assert.Equal(request.RequestId, error.RequestId);
    }

    private static void CreateDocxWithPages(string path, int pageCount, int picturePage)
    {
        const string picture =
            """<w:p><w:r><w:drawing><wp:inline><wp:extent cx="952500" cy="952500"/><a:graphic><a:graphicData><pic:pic><pic:blipFill><a:blip r:embed="rId1"/></pic:blipFill><pic:spPr/></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>""";
        string body = string.Join(
            """<w:p><w:r><w:br w:type="page"/></w:r></w:p>""",
            Enumerable.Range(1, pageCount).Select(page =>
                $"<w:p><w:r><w:t>Marker of page {page}</w:t></w:r></w:p>" + (page == picturePage ? picture : "")));
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(
            archive,
            "word/document.xml",
            """<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture"><w:body>"""
                + body + "</w:body></w:document>");
        WriteImageParts(archive);
    }

    private static void CreateDocxWithImage(string path)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(
            archive,
            "word/document.xml",
            // Inside a table cell, so the published references have to come from nested content too.
            """
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture"><w:body><w:p><w:r><w:t>Office shared image marker</w:t></w:r></w:p>
            <w:tbl><w:tblGrid><w:gridCol w:w="4320"/></w:tblGrid><w:tr><w:tc><w:p><w:r><w:drawing><wp:inline><wp:extent cx="952500" cy="952500"/><a:graphic><a:graphicData><pic:pic><pic:blipFill><a:blip r:embed="rId1"/></pic:blipFill><pic:spPr/></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p></w:tc></w:tr></w:tbl></w:body></w:document>
            """);
        WriteImageParts(archive);
    }

    private static void WriteImageParts(ZipArchive archive)
    {
        WriteEntry(
            archive,
            "word/_rels/document.xml.rels",
            """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="media/image1.png"/></Relationships>""");
        using Stream image = archive.CreateEntry(
            "word/media/image1.png",
            CompressionLevel.NoCompression).Open();
        image.Write(TestPng);
    }

    private static void WriteEntry(ZipArchive archive, string name, string contents)
    {
        using StreamWriter writer = new(archive.CreateEntry(name).Open());
        writer.Write(contents);
    }

    private static void AssertNoOfficeImageTempArtifacts(string writableRoot)
    {
        Assert.False(Directory.Exists(Path.Combine(writableRoot, "parser-raster")));
        Assert.False(Directory.Exists(Path.Combine(writableRoot, "parser-office-image")));
        Assert.False(Directory.Exists(Path.Combine(writableRoot, "office-image")));
        Assert.Empty(Directory.EnumerateFiles(
            writableRoot,
            "*.png",
            SearchOption.AllDirectories));
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(
                writableRoot,
                "*",
                SearchOption.AllDirectories),
            static path =>
            {
                string name = Path.GetFileName(path);
                return name.Contains("raster", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("office-image", StringComparison.OrdinalIgnoreCase);
            });
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        using var localTimeout = timeout is null
            ? null
            : new CancellationTokenSource(timeout.Value);
        using var linked = localTimeout is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                localTimeout.Token);
        CancellationToken effectiveToken = linked?.Token ?? cancellationToken;
        while (!condition())
            await Task.Delay(25, effectiveToken);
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
        catch (Win32Exception)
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

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "QuickLookNextParserHostTests",
            Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private static string NewRequestId() => Guid.NewGuid().ToString("n");

    private sealed class ParserHostTestSession : IAsyncDisposable
    {
        private int _disconnected;

        private ParserHostTestSession(
            NamedPipeServerStream pipe,
            Process host,
            PipeChannel channel,
            CancellationTokenSource timeout)
        {
            Pipe = pipe;
            Host = host;
            Channel = channel;
            TimeoutSource = timeout;
            WritableRoot = GetWritableRoot(host);
        }

        private NamedPipeServerStream Pipe { get; }
        private CancellationTokenSource TimeoutSource { get; }
        public Process Host { get; }
        public PipeChannel Channel { get; }
        public CancellationToken Token => TimeoutSource.Token;
        public string WritableRoot { get; }

        public static async Task<ParserHostTestSession> StartAsync(TimeSpan timeout)
        {
            string pipeName =
                $"quicklook_next_parser_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
            string token = RandomNumberGenerator.GetHexString(32);
            var pipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            Process? host = null;
            PipeChannel? channel = null;
            var timeoutSource = new CancellationTokenSource(timeout);
            try
            {
                host = StartHost(pipeName, token);
                await pipe.WaitForConnectionAsync(timeoutSource.Token);
                channel = new PipeChannel(pipe);
                await channel.SendAsync(
                    new Hello(Environment.ProcessId, token),
                    timeoutSource.Token);
                Assert.IsType<ParserReady>(
                    await channel.ReceiveAsync(timeoutSource.Token));
                return new ParserHostTestSession(
                    pipe,
                    host,
                    channel,
                    timeoutSource);
            }
            catch
            {
                channel?.Dispose();
                try { pipe.Dispose(); } catch { }
                if (host is not null)
                {
                    await StopHostAsync(host);
                    host.Dispose();
                }
                timeoutSource.Dispose();
                throw;
            }
        }

        public async Task DisconnectAndWaitForExitAsync()
        {
            if (Interlocked.Exchange(ref _disconnected, 1) == 0)
            {
                try { Channel.Dispose(); } catch { }
                try { Pipe.Dispose(); } catch { }
            }
            await Host.WaitForExitAsync(Token);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disconnected, 1) == 0)
            {
                try { Channel.Dispose(); } catch { }
                try { Pipe.Dispose(); } catch { }
            }
            await StopHostAsync(Host);
            Host.Dispose();
            TimeoutSource.Dispose();
        }

        private static Process StartHost(string pipeName, string token)
        {
            string hostPath = Path.Combine(
                AppContext.BaseDirectory,
                "ParserHost",
                "QuickLook.Next.ParserHost.exe");
            string writableRoot = Path.Combine(
                Path.GetTempPath(),
                "QuickLookNextParserHostTests",
                "host-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(writableRoot);
            foreach (string child in new[] { "logs", "archive-preview" })
                Directory.CreateDirectory(Path.Combine(writableRoot, child));
            try
            {
                return Process.Start(new ProcessStartInfo(hostPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    ArgumentList =
                    {
                        "--pipe",
                        pipeName,
                        "--session-token",
                        token,
                        "--writable-root",
                        writableRoot,
                    },
                }) ?? throw new InvalidOperationException("ParserHost did not start");
            }
            catch
            {
                TryDeleteDirectory(writableRoot);
                throw;
            }
        }

        private static async Task StopHostAsync(Process host)
        {
            string writableRoot = GetWritableRoot(host);
            try
            {
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                try { host.Kill(entireProcessTree: true); } catch { }
            }
            try
            {
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch { }
            TryDeleteDirectory(writableRoot);
        }

        private static string GetWritableRoot(Process host)
        {
            IList<string> arguments = host.StartInfo.ArgumentList;
            int index = arguments.IndexOf("--writable-root");
            return index >= 0 && index + 1 < arguments.Count
                ? arguments[index + 1]
                : throw new InvalidOperationException(
                    "ParserHost writable root was not configured");
        }
    }
}
