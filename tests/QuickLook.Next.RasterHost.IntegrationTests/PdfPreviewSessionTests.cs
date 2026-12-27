using System.Text;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class PdfPreviewSessionTests
{
    // A dark box in the top left quarter of the page.
    private const string Corner = "0 0 0 rg 0 {0} {1} {0} re f";

    [Fact]
    public async Task Sessions_report_the_size_of_every_page_unless_all_are_alike()
    {
        await WithSessionAsync([(300, 200), (300, 200), (600, 200), (150, 300)], session =>
        {
            PdfPageGeometry[] sizes = Assert.IsType<PdfPageGeometry[]>(session.PageGeometries);
            Assert.Equal(4, sizes.Length);
            Assert.Equal(new PdfPageGeometry(400, 266.67), sizes[0]);
            Assert.Equal(sizes[0], sizes[1]);
            Assert.Equal(new PdfPageGeometry(800, 266.67), sizes[2]);
            Assert.Equal(new PdfPageGeometry(200, 400), sizes[3]);
            return Task.CompletedTask;
        });
        await WithSessionAsync([(300, 200), (300, 200)], session =>
        {
            Assert.Null(session.PageGeometries);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Pages_are_drawn_upright_and_opaque_at_the_requested_size()
    {
        await WithSessionAsync([(300, 200), (150, 300)], async session =>
        {
            var wide = await session.RenderPageAsync(0, 2.5, CancellationToken.None);
            Assert.Equal((1000, 667), (wide.Width, wide.Height));
            Assert.Equal(0xFF000000, Pixel(wide, 100, 100));
            Assert.Equal(0xFFFFFFFF, Pixel(wide, 900, 100));
            Assert.Equal(0xFFFFFFFF, Pixel(wide, 100, 600));
            Assert.Equal(0xFFFFFFFF, Pixel(wide, 999, 666));

            var tall = await session.RenderPageAsync(1, 1, CancellationToken.None);
            Assert.Equal((200, 400), (tall.Width, tall.Height));
            Assert.Equal(0xFF000000, Pixel(tall, 20, 20));
            Assert.Equal(0xFFFFFFFF, Pixel(tall, 20, 390));
        });
    }

    [Fact]
    public async Task Large_pages_stay_within_the_pixel_budget_and_out_of_the_cache()
    {
        await WithSessionAsync([(1200, 900)], async session =>
        {
            var page = await session.RenderPageAsync(0, 1000, CancellationToken.None);
            Assert.InRange((long)page.Width * page.Height, PdfRenderBudget.MaxPixels * 99 / 100, PdfRenderBudget.MaxPixels * 101 / 100);
            Assert.Equal(1200 / 900d, page.Width / (double)page.Height, precision: 2);
            Assert.NotSame(page.Bgra, (await session.RenderPageAsync(0, 1000, CancellationToken.None)).Bgra);

            var small = await session.RenderPageAsync(0, 0.5, CancellationToken.None);
            Assert.Same(small.Bgra, (await session.RenderPageAsync(0, 0.5, CancellationToken.None)).Bgra);
        });
    }

    private static uint Pixel((byte[] Bgra, int Width, int Height) page, int x, int y)
        => BitConverter.ToUInt32(page.Bgra, (y * page.Width + x) * 4);

    private static async Task WithSessionAsync((int Width, int Height)[] pages, Func<PdfPreviewSession, Task> test)
    {
        string path = Path.Combine(Path.GetTempPath(), $"quicklook-next-pdf-session-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(path, CreatePdf(pages));
        try
        {
            await using PdfPreviewSession session = await PdfPreviewSession.OpenAsync(path);
            Assert.Equal((uint)pages.Length, session.PageCount);
            await test(session);
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    private static byte[] CreatePdf((int Width, int Height)[] pages)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Count {pages.Length} /Kids [{string.Join(' ', pages.Select((_, index) => $"{3 + 2 * index} 0 R"))}] >>",
        };
        for (int index = 0; index < pages.Length; index++)
        {
            var (width, height) = pages[index];
            string content = string.Format(System.Globalization.CultureInfo.InvariantCulture, Corner, height / 2, width / 2);
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Resources << >> /Contents {4 + 2 * index} 0 R >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int index = 0; index < objects.Count; index++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }
        int xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets)
            pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
