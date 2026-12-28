using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.ParserHost.IntegrationTests;

public sealed partial class ParserHostIntegrationTests
{
    [Fact]
    public async Task Pdf_documents_give_their_pages_after_their_file_is_gone()
    {
        await WithPdfHostAsync(async (channel, host, cancellationToken) =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"quicklook-pdf-{Guid.NewGuid():n}.bin");
            await File.WriteAllBytesAsync(path, CreatePdf("First page", "Second page"), cancellationToken);
            string document = await OpenPdfAsync(channel, host, path, "report.pdf", cancellationToken);
            PdfDocumentReady ready = Assert.IsType<PdfDocumentReady>(await channel.ReceiveAsync(cancellationToken));
            Assert.Equal(document, ready.RequestId);
            Assert.Equal(2, ready.Document.PageCount);
            PdfOutlineItem chapter = Assert.Single(ready.Document.Outline);
            Assert.Equal(new PdfOutlineItem("Chapter", 0, 1, 20, false), chapter);

            // The host needs its HANDLE no longer.
            await WaitUntilAsync(() => TryOverwriteFile(path, "released"), cancellationToken);
            File.Delete(path);

            PdfPagesReady pages = Assert.IsType<PdfPagesReady>(
                await AskForPagesAsync(channel, document, 0, 8, cancellationToken));
            Assert.Equal(["First page", "Second page"], pages.Pages.Select(page => page.Text));
            PdfPageText page = pages.Pages[1];
            Assert.Equal((200.0, 100.0), (page.Width, page.Height));
            PdfTextLine line = Assert.Single(page.Lines);
            // Courier, ten points high and six wide, ten points from the left and fifty from the top.
            Assert.Equal((0, 1_000, 5_000 - 850, 1_070), (line.Start, line.X, line.Y, line.Height));
            Assert.Equal(Enumerable.Repeat(600, "Second page".Length), line.Advances);
            Assert.Null(line.Direction);

            pages = Assert.IsType<PdfPagesReady>(
                await AskForPagesAsync(channel, document, 1, 1, cancellationToken));
            Assert.Equal(1, Assert.Single(pages.Pages).PageIndex);
            pages = Assert.IsType<PdfPagesReady>(
                await AskForPagesAsync(channel, document, 2, 1, cancellationToken));
            Assert.Empty(pages.Pages);
        });
    }

    [Fact]
    public async Task Pdf_pages_need_an_open_document_and_valid_numbers()
    {
        await WithPdfHostAsync(async (channel, host, cancellationToken) =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"quicklook-pdf-{Guid.NewGuid():n}.pdf");
            await File.WriteAllBytesAsync(path, CreatePdf("Page"), cancellationToken);
            try
            {
                string document = await OpenPdfAsync(channel, host, path, "report.pdf", cancellationToken);
                Assert.IsType<PdfDocumentReady>(await channel.ReceiveAsync(cancellationToken));
                foreach ((int first, int count) in new[] { (-1, 1), (0, 0), (0, 9), (int.MaxValue, 1) })
                {
                    Assert.IsType<PreviewError>(
                        await AskForPagesAsync(channel, document, first, count, cancellationToken));
                }

                string unknown = Guid.NewGuid().ToString("n");
                Assert.IsType<PreviewError>(await AskForPagesAsync(channel, unknown, 0, 1, cancellationToken));
                await channel.SendAsync(new PdfDocumentClose(unknown), cancellationToken);

                await channel.SendAsync(new PdfDocumentClose(document), cancellationToken);
                Assert.IsType<PreviewError>(await AskForPagesAsync(channel, document, 0, 1, cancellationToken));

                // Closed documents make room for others, and get an answer even when that is too late.
                for (int index = 0; index < 12; index++)
                {
                    string request = await OpenPdfAsync(channel, host, path, "report.pdf", cancellationToken);
                    if (index % 2 == 0)
                        Assert.IsType<PdfDocumentReady>(await ReceiveAsync(channel, request, cancellationToken));
                    await channel.SendAsync(new PdfDocumentClose(request), cancellationToken);
                    if (index % 2 != 0)
                        await ReceiveAsync(channel, request, cancellationToken);
                }
                string last = await OpenPdfAsync(channel, host, path, "report.pdf", cancellationToken);
                Assert.IsType<PdfDocumentReady>(await ReceiveAsync(channel, last, cancellationToken));
                await WaitUntilAsync(() => TryOverwriteFile(path, "released"), cancellationToken);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Theory]
    [InlineData("%PDF-1.4\nnot a document", "report.pdf")]
    [InlineData("%PDF-1.4\nnot a document", "report.txt")]
    [InlineData("", "report.pdf")]
    public async Task Broken_pdf_documents_release_their_file(string content, string logicalPath)
    {
        await WithPdfHostAsync(async (channel, host, cancellationToken) =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"quicklook-pdf-{Guid.NewGuid():n}.pdf");
            await File.WriteAllTextAsync(path, content, cancellationToken);
            try
            {
                string document = await OpenPdfAsync(channel, host, path, logicalPath, cancellationToken);
                PreviewError error = Assert.IsType<PreviewError>(await channel.ReceiveAsync(cancellationToken));
                Assert.Equal(document, error.RequestId);
                Assert.IsType<PreviewError>(await AskForPagesAsync(channel, document, 0, 1, cancellationToken));
                await WaitUntilAsync(() => TryOverwriteFile(path, "released"), cancellationToken);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    private static async Task WithPdfHostAsync(Func<PipeChannel, Process, CancellationToken, Task> test)
    {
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
            await test(channel, host, timeout.Token);
            host.Refresh();
            Assert.False(host.HasExited);
        }
        finally
        {
            if (!host.HasExited)
                host.Kill(entireProcessTree: true);
            await host.WaitForExitAsync();
        }
    }

    private static async Task<string> OpenPdfAsync(
        PipeChannel channel, Process host, string path, string logicalPath, CancellationToken cancellationToken)
    {
        string request = Guid.NewGuid().ToString("n");
        var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(path);
        using (pinned.Handle)
        {
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            await channel.SendAsync(
                new PdfDocumentOpenHandle(request, hostHandle, pinned.Length, logicalPath), cancellationToken);
        }
        return request;
    }

    private static async Task<ControlMessage> AskForPagesAsync(
        PipeChannel channel, string document, int first, int count, CancellationToken cancellationToken)
    {
        string request = Guid.NewGuid().ToString("n");
        await channel.SendAsync(new PdfPagesOpen(request, document, first, count), cancellationToken);
        return await ReceiveAsync(channel, request, cancellationToken);
    }

    /// <summary>The answer to a request, after late ones to others that were closed.</summary>
    private static async Task<ControlMessage> ReceiveAsync(
        PipeChannel channel, string request, CancellationToken cancellationToken)
    {
        while (true)
        {
            ControlMessage? message = await channel.ReceiveAsync(cancellationToken);
            Assert.NotNull(message);
            string answered = message switch
            {
                PdfDocumentReady ready => ready.RequestId,
                PdfPagesReady ready => ready.RequestId,
                PreviewError error => error.RequestId,
                _ => throw new InvalidOperationException($"Unexpected {message.GetType().Name}."),
            };
            if (answered == request)
                return message;
        }
    }

    /// <summary>A PDF with a line of text on each page, and a title that leads to the last one.</summary>
    private static byte[] CreatePdf(params string[] pages)
    {
        var objects = new List<string>
        {
            "<</Type/Catalog/Pages 2 0 R/Outlines 4 0 R>>",
            $"<</Type/Pages/Count {pages.Length}/MediaBox[0 0 200 100]/Resources<</Font<</F 3 0 R>>>>/Kids["
                + string.Join(' ', pages.Select((_, index) => $"{6 + index * 2} 0 R")) + "]>>",
            "<</Type/Font/Subtype/Type1/BaseFont/Courier>>",
            "<</Type/Outlines/First 5 0 R/Last 5 0 R/Count 1>>",
            $"<</Title(Chapter)/Parent 4 0 R/Dest[{4 + pages.Length * 2} 0 R/XYZ 0 80 null]>>",
        };
        for (int index = 0; index < pages.Length; index++)
        {
            string content = $"BT /F 10 Tf 10 50 Td ({pages[index]}) Tj ET";
            objects.Add($"<</Type/Page/Parent 2 0 R/Contents {7 + index * 2} 0 R>>");
            objects.Add($"<</Length {content.Length}>>stream\n{content}\nendstream");
        }

        var pdf = new StringBuilder("%PDF-1.4\n");
        var table = new StringBuilder($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        for (int index = 0; index < objects.Count; index++)
        {
            table.Append($"{pdf.Length:D10} 00000 n \n");
            pdf.Append($"{index + 1} 0 obj{objects[index]}endobj\n");
        }
        int start = pdf.Length;
        pdf.Append(table).Append($"trailer<</Root 1 0 R/Size {objects.Count + 1}>>\nstartxref\n{start}\n%%EOF");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
