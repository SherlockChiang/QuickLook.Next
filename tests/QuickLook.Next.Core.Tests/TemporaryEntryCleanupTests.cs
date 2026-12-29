using Xunit;

namespace QuickLook.Next.App;

public sealed class TemporaryEntryCleanupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ql-entry-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task An_entry_that_a_host_still_reads_goes_once_it_is_free()
    {
        string file = Entry(Guid.NewGuid().ToString("N"));
        var host = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        int waits = 0;
        await TemporaryEntryCleanup.DeleteAsync(file, _ =>
        {
            Assert.True(File.Exists(file));
            if (++waits == 3)
                host.Dispose();
            return Task.CompletedTask;
        });
        Assert.Equal(3, waits);
        Assert.False(Directory.Exists(Path.GetDirectoryName(file)));
    }

    [Fact]
    public async Task An_entry_in_use_is_not_tried_forever()
    {
        string file = Entry(Guid.NewGuid().ToString("N"));
        using var host = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        int waits = 0;
        await TemporaryEntryCleanup.DeleteAsync(file, _ =>
        {
            waits++;
            return Task.CompletedTask;
        });
        Assert.Equal(5, waits);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task An_entry_that_is_gone_needs_no_other_attempt()
        => await TemporaryEntryCleanup.DeleteAsync(
            Path.Combine(_root, "gone", "entry.jpg"), _ => throw new InvalidOperationException());

    [Fact]
    public void A_later_start_takes_only_old_entries()
    {
        string old = Entry(Guid.NewGuid().ToString("N"));
        string recent = Entry(Guid.NewGuid().ToString("N"));
        string other = Entry("something else");
        DateTime now = DateTime.UtcNow;
        foreach (string file in new[] { old, other })
            Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(file)!, now.AddDays(-2));

        TemporaryEntryCleanup.DeleteLeftovers(_root, now);

        Assert.False(Directory.Exists(Path.GetDirectoryName(old)));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Only_successful_drops_hold_the_file_for_the_receiver(bool copied, int expectedWaits)
    {
        string file = Entry(Guid.NewGuid().ToString("N"));
        int waits = 0;
        await TemporaryEntryCleanup.FinishExportAsync(file, copied, ms =>
        {
            Assert.True(ms > 0);
            Assert.True(File.Exists(file));
            waits++;
            return Task.CompletedTask;
        });
        Assert.Equal(expectedWaits, waits);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Startup_only_removes_old_named_drag_files_inside_owned_directories()
    {
        string OldFile(string folder)
        {
            string file = Entry(folder);
            string named = Path.Combine(Path.GetDirectoryName(file)!, "Report.pdf");
            File.Move(file, named);
            Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(named)!, DateTime.UtcNow.AddDays(-2));
            return named;
        }
        string drag = OldFile(Path.Combine("outgoing", Guid.NewGuid().ToString("N")));
        string unrelated = OldFile(Path.Combine("outgoing", "other"));
        string outside = OldFile(Guid.NewGuid().ToString("N"));
        TemporaryEntryCleanup.DeleteLeftovers(_root, DateTime.UtcNow);
        Assert.False(File.Exists(drag));
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(outside));
    }

    private string Entry(string folder)
    {
        string file = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, folder)).FullName, "entry.jpg");
        File.WriteAllText(file, "x");
        return file;
    }
}
