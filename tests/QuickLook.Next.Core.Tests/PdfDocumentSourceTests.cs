using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class PdfDocumentSourceTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    private readonly FakeHost _host = new();
    private readonly PdfDocumentSource _source;

    public PdfDocumentSourceTests()
    {
        File.WriteAllText(_path, "content");
        _source = new PdfDocumentSource(_host);
        SetSource();
    }

    public void Dispose()
    {
        _source.Clear();
        File.Delete(_path);
    }

    [Fact]
    public async Task Nothing_is_read_before_someone_asks_and_then_once()
    {
        Assert.Empty(_host.Opens);
        int opened = 0;
        _source.Opened += _ => opened++;

        Task<PdfDocumentInfo?> first = _source.OpenAsync(), second = _source.OpenAsync();
        Assert.Single(_host.Opens);
        _host.Open(40);
        Assert.Equal(40, (await first)!.PageCount);
        Assert.Same(await first, await second);
        Assert.Same(await first, _source.Info);
        Assert.Equal(1, opened);
        Assert.True(_source.IsAvailable);
    }

    [Fact]
    public async Task Pages_come_in_groups_and_are_asked_for_once()
    {
        Task<PdfPageLines?> page = _source.ReadAsync(3, 30);
        Task<PdfPageLines?> same = _source.ReadAsync(3, 3), other = _source.ReadAsync(5, 5);
        _host.Open(40);
        Assert.Equal((3, 8), Assert.Single(_host.Reads).Range);
        _host.Answer(3, 4);
        Assert.Equal("page 3", (await page)!.Text);
        Assert.Same(await page, await same);
        Assert.Equal("page 5", (await other)!.Text);
        Assert.NotNull(_source.Page(6));

        // An answer may hold fewer pages. The others are asked for again.
        Assert.Null(_source.Page(7));
        Task<PdfPageLines?> later = _source.ReadAsync(6, 9);
        Assert.True(later.IsCompletedSuccessfully);
        later = _source.ReadAsync(7, 9);
        Assert.Equal((7, 3), _host.Reads[^1].Range);
        _host.Answer(7, 3);
        Assert.Equal("page 7", (await later)!.Text);

        Assert.Null(await _source.ReadAsync(40, 41));
        Assert.Null(await _source.ReadAsync(-1, 1));
        later = _source.ReadAsync(39, 60);
        Assert.Equal((39, 1), _host.Reads[^1].Range);
        _host.Answer(39, 1);
        Assert.NotNull(await later);
    }

    [Fact]
    public async Task Pages_that_were_not_used_for_long_are_let_go()
    {
        SetSource(1_000);
        Task<PdfPageLines?> page = _source.ReadAsync(0, 0);
        _host.Open(1_000);
        _host.Answer(0, 1);
        await page;
        for (int index = 1; index <= PdfDocumentSource.MaxKeptPages; index++)
        {
            page = _source.ReadAsync(index, index);
            _host.Answer(index, 1);
            await page;
            Assert.NotNull(_source.Page(0));
        }
        Assert.Null(_source.Page(1));
        Assert.NotNull(_source.Page(2));
    }

    [Fact]
    public async Task Another_file_ends_the_document_and_late_answers_are_ignored()
    {
        Task<PdfDocumentInfo?> late = _source.OpenAsync();
        SetSource();
        Assert.True(_host.Opens[0].Token.IsCancellationRequested);
        _host.Open(40, 0);
        Assert.Null(await late);
        Assert.Equal(["0"], _host.Closed);

        Task<PdfPageLines?> page = _source.ReadAsync(0, 0);
        _host.Open(40, 1);
        SetSource();
        Assert.True(_host.Reads[0].Token.IsCancellationRequested);
        _host.Answer(0, 1);
        Assert.Null(await page);
        Assert.Null(_source.Page(0));
        Assert.Equal(["0", "1"], _host.Closed);
        Assert.Null(_source.Info);
    }

    [Fact]
    public async Task A_document_that_was_lost_is_opened_again_a_few_times()
    {
        int opened = 0;
        _source.Opened += _ => opened++;
        for (int index = 0; index < 3; index++)
        {
            Task<PdfPageLines?> page = _source.ReadAsync(index, index);
            _host.Open(40);
            _host.Answer(index, 1);
            Assert.NotNull(await page);
            _host.Lose();
        }
        Assert.Equal(1, opened);
        Assert.Null(await _source.ReadAsync(5, 5));
        Assert.Equal(3, _host.Opens.Count);
        Assert.False(_source.IsAvailable);
        // What was read stays.
        Assert.NotNull(_source.Page(1));
        Assert.Empty(_host.Closed);
    }

    [Fact]
    public void A_document_that_was_closed_for_a_search_is_opened_whenever_it_is_wanted()
        => WindowThread.Run(async () =>
        {
            int opened = 0;
            _source.Opened += _ => opened++;
            for (int index = 0; index < 5; index++)
            {
                Task<PdfPageLines?> page = _source.ReadAsync(index, index);
                _host.Open(40);
                await WindowThread.Idle();
                // The search began before the host was asked for the page.
                _host.CloseForSearch();
                _host.Reads[^1].Answer.SetResult([]);
                await WindowThread.Idle();
                Assert.False(page.IsCompleted);
                _host.Open(40);
                await WindowThread.Idle();
                _host.Answer(index, 1);
                Assert.NotNull(await page);
                _host.CloseForSearch();
            }
            Assert.Equal(1, opened);
            Assert.Equal(10, _host.Opens.Count);
            Assert.True(_source.IsAvailable);
            _source.Clear();
            Assert.Empty(_host.Closed);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_that_fails_does_not_get_the_file_again(bool throws)
    {
        Task<PdfPageLines?> page = _source.ReadAsync(0, 0);
        _host.Open(40);
        if (throws)
            _host.Reads[0].Answer.SetException(new TimeoutException());
        else
            _host.Reads[0].Answer.SetResult(null);
        Assert.Null(await page);
        Assert.False(_source.IsAvailable);
        Assert.Null(await _source.OpenAsync());
        Assert.Single(_host.Opens);
        // The next file is another matter.
        SetSource();
        Assert.True(_source.IsAvailable);
        _ = _source.OpenAsync();
        Assert.Equal(2, _host.Opens.Count);
    }

    [Fact]
    public async Task Documents_with_other_pages_than_shown_are_not_used()
    {
        Task<PdfPageLines?> page = _source.ReadAsync(0, 0);
        _host.Open(39);
        Assert.Null(await page);
        Assert.Null(_source.Info);
        Assert.False(_source.IsAvailable);
        Assert.Equal(["0"], _host.Closed);
    }

    [Fact]
    public async Task Documents_that_cannot_be_read_have_no_pages()
    {
        Task<PdfPageLines?> page = _source.ReadAsync(0, 0);
        _host.Opens[0].Answer.SetResult(null);
        Assert.Null(await page);
        Assert.False(_source.IsAvailable);
        Assert.Empty(_host.Reads);
    }

    private void SetSource(int pageCount = 40)
        => _source.SetSource(
            File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), 7, "a.pdf", pageCount);

    /// <summary>Goes on after each await on the same thread, in order, like the thread of a window.</summary>
    private sealed class WindowThread : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public static async Task Idle()
        {
            for (int turn = 0; turn < 10; turn++)
                await Task.Yield();
        }

        public static void Run(Func<Task> action)
        {
            var thread = new WindowThread();
            SynchronizationContext? before = Current;
            SetSynchronizationContext(thread);
            try
            {
                Task task = action();
                while (!task.IsCompleted && thread._queue.TryTake(out var next, TimeSpan.FromSeconds(10)))
                    next.Callback(next.State);
                Assert.True(task.IsCompleted, "Nothing goes on.");
                task.GetAwaiter().GetResult();
            }
            finally
            {
                SetSynchronizationContext(before);
            }
        }
    }

    private sealed class FakeHost : IPdfDocumentHost
    {
        private int _generation;
        private string? _open;

        public List<(SafeFileHandle Source, CancellationToken Token, TaskCompletionSource<PdfDocumentSession?> Answer)> Opens { get; } = [];
        public List<((int First, int Count) Range, CancellationToken Token, TaskCompletionSource<PdfPageText[]?> Answer)> Reads { get; } = [];
        public List<string> Closed { get; } = [];

        public Task<PdfDocumentSession?> OpenAsync(SafeFileHandle source, long length, string logicalPath, CancellationToken token)
        {
            Assert.Equal((7, "a.pdf"), (length, logicalPath));
            Assert.False(source.IsClosed);
            var answer = new TaskCompletionSource<PdfDocumentSession?>();
            Opens.Add((source, token, answer));
            return answer.Task;
        }

        public Task<PdfPageText[]?> ReadPagesAsync(PdfDocumentSession document, int first, int count, CancellationToken token)
        {
            Assert.True(IsOpen(document));
            var answer = new TaskCompletionSource<PdfPageText[]?>();
            Reads.Add(((first, count), token, answer));
            return answer.Task;
        }

        public bool IsOpen(PdfDocumentSession document) => IsRunning(document) && document.RequestId == _open;

        public bool IsRunning(PdfDocumentSession document) => document.Generation == _generation;

        public void Close(PdfDocumentSession document) => Closed.Add(document.RequestId);

        public void CloseForSearch() => _open = null;

        public void Open(int pageCount, int? index = null)
        {
            int open = index ?? Opens.Count - 1;
            _open = $"{open}";
            Opens[open].Answer.SetResult(new($"{open}", _generation, new PdfDocumentInfo(pageCount, [], false)));
        }

        public void Answer(int first, int count)
            => Reads[^1].Answer.SetResult([.. Enumerable.Range(first, count).Select(index =>
                new PdfPageText(index, 100, 100, $"page {index}", [], false, false))]);

        public void Lose() => _generation++;
    }
}
