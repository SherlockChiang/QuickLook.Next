using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class RasterHostPdfThumbnailTests
{
    // One colour per page tells which one was drawn.
    private static readonly (int Width, int Height, string Fill, byte[] Bgra)[] Pages =
    [
        (600, 800, "1 0 0", [0, 0, 255, 255]),
        (800, 400, "0 1 0", [0, 255, 0, 255]),
        (600, 800, "0 0 1", [255, 0, 0, 255]),
    ];

    [Fact]
    public async Task Small_pages_leave_the_pages_that_are_read_alone()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipeName = $"quicklook_next_raster_pdf_thumbnail_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = Process.Start(new ProcessStartInfo(
            Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string path = Path.Combine(Path.GetTempPath(), $"quicklook-next-pdf-thumbnail-{Guid.NewGuid():N}.pdf");
        bool hostExited = false;
        try
        {
            await File.WriteAllBytesAsync(path, CreatePdf(), timeout.Token);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));
            // Read all the time, as RasterHostSupervisor does.
            var received = Channel.CreateUnbounded<ControlMessage>();
            _ = ReadAllAsync();

            string document = await OpenAsync();
            for (int page = 0; page < Pages.Length; page++)
            {
                string id = await RequestAsync(document, page);
                var ready = Assert.IsType<PreviewImagePixelsReady>(await NextAsync());
                Assert.Equal((id, document), (ready.RequestId, ready.PreviewRequestId));
                Assert.Equal(PdfRenderBudget.FitThumbnail(Pages[page].Width, Pages[page].Height, 132, 188), (ready.Width, ready.Height));
                using (SharedSectionView pixels = SharedSectionView.DuplicateAndMapReadOnly(
                    host.SafeHandle, ready.SectionHandle, ready.Width * ready.Height * 4))
                {
                    int middle = (ready.Height / 2 * ready.Width + ready.Width / 2) * 4;
                    Assert.Equal(Pages[page].Bgra, pixels.Bytes.Slice(middle, 4).ToArray());
                }
                await channel.SendAsync(new PreviewImagePixelsClose(id), timeout.Token);
            }

            // Pages that are read come first, although they were asked for last.
            for (int page = 0; page < Pages.Length; page++)
                await channel.SendAsync(new PreviewPageOpen(document, page, page + 1, 4), timeout.Token);
            string small = await RequestAsync(document, 0);
            for (int page = 0; page < Pages.Length; page++)
                Assert.IsType<PreviewSurface>(await NextAsync());
            Assert.Equal(small, Assert.IsType<PreviewImagePixelsReady>(await NextAsync()).RequestId);
            await channel.SendAsync(new PreviewImagePixelsClose(small), timeout.Token);

            // Every request is answered: one for a page or a document that is not there, and one whose
            // document is closed before.
            string missing = await RequestAsync(document, Pages.Length);
            Assert.Equal(missing, Assert.IsType<PreviewError>(await NextAsync()).RequestId);
            string unknown = await RequestAsync(RandomNumberGenerator.GetHexString(32), 0);
            Assert.Equal(unknown, Assert.IsType<PreviewError>(await NextAsync()).RequestId);
            await channel.SendAsync(new PreviewClose(document), timeout.Token);
            string late = await RequestAsync(document, 0);
            Assert.Equal(late, Assert.IsType<PreviewError>(await NextAsync()).RequestId);

            // Nothing holds the file any more.
            while (true)
            {
                try { File.Delete(path); break; }
                catch (IOException) { await Task.Delay(20, timeout.Token); }
            }
            Assert.False(host.HasExited);

            async Task<string> OpenAsync()
            {
                string id = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                var source = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
                using (source.Handle)
                {
                    await channel.SendAsync(new PreviewOpenHandle(
                        id, WindowsHandleTransfer.DuplicateFileToProcess(source.Handle, host.SafeHandle), source.Length, path,
                        new FileProbe(path, ".pdf", "%PDF"u8.ToArray()) { Kind = "pdf", Size = source.Length }), timeout.Token);
                }
                Assert.Equal(Pages.Length, Assert.IsType<PreviewReady>(await NextAsync()).PageCount);
                return id;
            }

            async Task<string> RequestAsync(string documentId, int page)
            {
                string id = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                await channel.SendAsync(new PreviewPageThumbnailOpen(id, documentId, page, 132, 188), timeout.Token);
                return id;
            }

            async Task ReadAllAsync()
            {
                try
                {
                    while (await channel.ReceiveAsync(timeout.Token) is { } message)
                        received.Writer.TryWrite(message);
                    received.Writer.Complete();
                }
                catch (Exception exception)
                {
                    received.Writer.Complete(exception);
                }
            }

            async Task<ControlMessage> NextAsync()
            {
                if (!await received.Reader.WaitToReadAsync(timeout.Token) || !received.Reader.TryRead(out ControlMessage? message))
                    throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed during the thumbnail test");
                if (message is PreviewSurface surface)
                    await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                return message;
            }
        }
        finally
        {
            try { hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host); }
            finally { try { File.Delete(path); } catch { } }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    private static byte[] CreatePdf()
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', Pages.Select((_, page) => $"{3 + page * 2} 0 R"))}] /Count {Pages.Length} >>",
        };
        foreach (var (width, height, fill, _) in Pages)
        {
            string content = $"{fill} rg 0 0 {width} {height} re f";
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Resources << >> /Contents {objects.Count + 2} 0 R >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }
        var file = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        foreach (string item in objects)
        {
            offsets.Add(file.Length);
            file.Append($"{offsets.Count} 0 obj\n{item}\nendobj\n");
        }
        int xref = file.Length;
        file.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets)
            file.Append($"{offset:D10} 00000 n \n");
        file.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(file.ToString());
    }
}
