using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class OfficePageSourceTests
{
    [Fact]
    public void Pages_are_requested_ahead_of_the_viewport_one_request_at_a_time()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(first: 1, count: 16, represented: 100));

        Assert.Equal(100, source.PageCount);
        source.Want(0, 1);
        Assert.Empty(host.Requests);

        source.Want(8, 9);
        source.Want(9, 10);
        FakeRequest request = Assert.Single(host.Requests);
        Assert.Equal((17, 16), (request.FirstPage, request.PageCount));

        request.Answer(Layout(17, 16, 100));
        Assert.Equal(1, host.Changes);
        Assert.NotNull(source.PageOrNull(31));
        Assert.Null(source.PageOrNull(32));
        Assert.Single(host.Requests);
    }

    [Fact]
    public void Jump_to_far_pages_stops_the_running_request_and_ignores_its_late_answer()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 500));
        source.Want(16, 17);
        source.Want(300, 301);

        Assert.Equal(2, host.Requests.Count);
        Assert.True(host.Requests[0].Token.IsCancellationRequested);
        Assert.Equal((301, 16), (host.Requests[1].FirstPage, host.Requests[1].PageCount));

        host.Requests[0].Answer(Layout(17, 16, 500));
        Assert.Null(source.PageOrNull(16));
        Assert.Equal(0, host.Changes);
        host.Requests[1].Answer(Layout(301, 16, 500));
        Assert.NotNull(source.PageOrNull(300));
    }

    [Fact]
    public void Scrolling_back_requests_the_pages_before_the_viewport()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 500));
        source.Want(300, 301);
        host.Requests[0].Answer(Layout(301, 16, 500));

        source.Want(299, 300);
        Assert.Equal((285, 16), (host.Requests[^1].FirstPage, host.Requests[^1].PageCount));
    }

    [Fact]
    public void Scrolling_back_steadily_reads_whole_batches_and_never_starts_over()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 500));
        source.Want(400, 400);
        host.Requests[0].Answer(Layout(401, 16, 500));

        for (int page = 399; page >= 300; page--)
        {
            source.Want(page, page + 1);
            // Two more pages pass by before an answer comes.
            if (page % 2 == 0 && host.Requests[^1] is { IsAnswered: false } request)
                request.Answer(Layout(request.FirstPage, request.PageCount, 500));
            Assert.NotNull(source.PageOrNull(page + 1));
        }

        Assert.InRange(host.Requests.Count, 1, 10);
        Assert.DoesNotContain(host.Requests, static request => request.Token.IsCancellationRequested);
    }

    [Fact]
    public void Running_request_that_brings_the_page_in_view_is_not_started_over()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 500));
        source.Want(100, 101);

        source.Want(105, 106);

        FakeRequest request = Assert.Single(host.Requests);
        Assert.False(request.Token.IsCancellationRequested);
        // The answer ended before the page in view, so that page comes next.
        request.Answer(Layout(101, 3, 500));
        Assert.Equal(106, host.Requests[^1].FirstPage);
    }

    [Fact]
    public void Scrolling_back_asks_only_for_what_an_answer_can_carry()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 500));
        source.Want(400, 400);
        host.Requests[^1].Answer(Layout(401, 3, 500));
        Assert.Equal(404, host.Requests[^1].FirstPage);
        host.Requests[^1].Answer(Layout(404, 3, 500));
        Assert.Equal(407, host.Requests[^1].FirstPage);
        host.Requests[^1].Answer(Layout(407, 3, 500));

        // A longer range would end before the pages next to the viewport.
        Assert.Equal((398, 3), (host.Requests[^1].FirstPage, host.Requests[^1].PageCount));
    }

    [Fact]
    public void Jump_to_last_page_reads_it_before_any_neighbours()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 500));
        source.Want(499, 499);
        FakeRequest request = Assert.Single(host.Requests);
        Assert.Equal((500, 1), (request.FirstPage, request.PageCount));
        request.Answer(Layout(500, 1, 500));
        Assert.NotNull(source.PageOrNull(499));
        Assert.Equal((484, 16), (host.Requests[^1].FirstPage, host.Requests[^1].PageCount));
    }

    [Fact]
    public void Short_answer_on_reverse_jump_prefetches_in_the_new_direction()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 500));
        source.Want(400, 400);
        source.Want(200, 200);
        host.Requests[^1].Answer(Layout(201, 1, 500));
        Assert.Equal((200, 1), (host.Requests[^1].FirstPage, host.Requests[^1].PageCount));
        host.Requests[^1].Answer(Layout(200, 1, 500));
        Assert.Equal((198, 2), (host.Requests[^1].FirstPage, host.Requests[^1].PageCount));
    }

    [Fact]
    public void Short_answer_is_continued_where_it_ended()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 100));
        source.Want(16, 17);

        // These pages would have outgrown one message.
        host.Requests[0].Answer(Layout(17, 1, 100));

        Assert.Equal(2, host.Requests.Count);
        Assert.Equal(18, host.Requests[1].FirstPage);
        Assert.NotNull(source.PageOrNull(16));
    }

    [Fact]
    public void Estimated_page_count_is_replaced_by_the_exact_one_without_scrolling()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 256, total: 900, isEstimate: true));

        Assert.Equal(900, source.PageCount);
        source.Want(0, 0);
        Assert.Equal(17, Assert.Single(host.Requests).FirstPage);
        host.Requests[0].Answer(Layout(17, 16, 871));

        Assert.Equal(871, source.PageCount);
        Assert.Equal(871, source.TotalPageCount);
        Assert.Single(host.Requests);
    }

    [Fact]
    public void Only_the_current_parent_reports_a_confirmed_total_even_if_the_guess_was_right()
    {
        var host = new FakeHost();
        var source = host.Open(Layout(1, 16, 256, total: 7_770, isEstimate: true));
        var changes = new List<(string, int)>();
        source.PageCountResolved += (parent, total) => changes.Add((parent, total));
        source.Want(0, 0);
        source.Start("other", Layout(1, 16, 256, total: 600, isEstimate: true));
        host.Requests[0].Answer(Layout(17, 16, 500));
        Assert.True(source.TotalIsEstimate);
        Assert.Empty(changes);
        source.Want(0, 0);
        host.Requests[1].Answer(Layout(17, 16, 600));
        Assert.False(source.TotalIsEstimate);
        source.Want(32, 32);
        host.Requests[2].Answer(Layout(33, 16, 600));
        Assert.Equal(("other", 600), Assert.Single(changes));
    }

    [Fact]
    public void Failed_count_probe_never_promotes_a_guess_to_a_confirmed_total()
    {
        var host = new FakeHost();
        var source = host.Open(Layout(1, 16, 256, total: 7_770, isEstimate: true));
        var totals = new List<int>();
        source.PageCountResolved += (_, total) => totals.Add(total);
        source.Want(0, 0);
        host.Requests[0].Answer(null);
        Assert.True(source.TotalIsEstimate);
        Assert.Empty(totals);
        source.Want(32, 32);
        host.Requests[1].Answer(Layout(33, 16, 600));
        Assert.False(source.TotalIsEstimate);
        Assert.Equal(600, source.PageCount);
        Assert.Equal(600, Assert.Single(totals));
    }

    [Fact]
    public void Document_that_ends_before_the_requested_pages_only_corrects_the_count()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 256, total: 900, isEstimate: true));
        source.Want(899, 899);
        Assert.Equal(900, host.Requests[0].FirstPage);
        host.Requests[0].Answer(Layout(900, 0, 700));

        Assert.Equal(700, source.PageCount);
        Assert.False(source.HasFailed(699));
        // The end of the document is what is in view now.
        Assert.Equal((700, 1), (host.Requests[^1].FirstPage, host.Requests[^1].PageCount));
    }

    [Fact]
    public void Failed_reverse_prefetch_waits_for_visibility_then_reads_just_that_page()
    {
        var host = new FakeHost();
        var source = host.Open(Layout(1, 16, 500));
        source.Want(300, 300);
        host.Requests[0].Answer(Layout(301, 16, 500));
        Assert.Equal((285, 16), (host.Requests[1].FirstPage, host.Requests[1].PageCount));
        host.Requests[1].Answer(null);
        source.Want(300, 300);

        Assert.Equal(2, host.Requests.Count);
        Assert.DoesNotContain(Enumerable.Range(284, 16), source.HasFailed);
        source.Want(299, 300);
        var retry = host.Requests[^1];
        Assert.Equal((300, 1), (retry.FirstPage, retry.PageCount));
        retry.Answer(Layout(300, 1, 500));
        Assert.NotNull(source.PageOrNull(299));
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public void Failed_single_page_prefetch_that_became_visible_gets_one_retry()
    {
        var host = new FakeHost();
        var source = host.Open(Layout(1, 16, 17));
        source.Want(15, 15);
        source.Want(16, 16);
        Assert.Single(host.Requests).Answer(null);
        Assert.False(source.HasFailed(16));
        var retry = host.Requests[^1];
        Assert.Equal((17, 1), (retry.FirstPage, retry.PageCount));
        retry.Answer(null);
        source.Want(16, 16);
        Assert.True(source.HasFailed(16));
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public void A_failed_probe_does_not_hide_later_pages_or_follow_another_parent()
    {
        var host = new FakeHost();
        var source = host.Open(Layout(1, 16, 256, total: 900, isEstimate: true));
        source.Want(0, 0);
        host.Requests[0].Answer(null);
        source.Want(16, 16);
        var retry = host.Requests[^1];
        Assert.Equal((17, 1), (retry.FirstPage, retry.PageCount));

        source.Start("other", Layout(1, 16, 500));
        retry.Answer(null);
        Assert.True(retry.Token.IsCancellationRequested);
        source.Want(16, 16);
        Assert.Equal((17, 16), (host.Requests[^1].FirstPage, host.Requests[^1].PageCount));
    }

    [Fact]
    public void Failed_pages_are_not_retried_until_someone_comes_back_to_them()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 500));
        source.Want(16, 17);
        host.Requests[0].Answer(null);

        // One bad page in a batch must not take down its healthy neighbour.
        Assert.Equal((17, 1), (host.Requests[^1].FirstPage, host.Requests[^1].PageCount));
        host.Requests[1].Answer(null);
        Assert.Equal((18, 1), (host.Requests[^1].FirstPage, host.Requests[^1].PageCount));
        host.Requests[2].Answer(Layout(18, 1, 500));
        Assert.True(source.HasFailed(16));
        Assert.NotNull(source.PageOrNull(17));
        Assert.Equal(3, host.Changes);
        source.Want(16, 17);
        Assert.Equal(3, host.Requests.Count);

        source.Want(200, 200);
        host.Requests[3].Answer(Layout(201, 16, 500));
        Assert.False(source.HasFailed(16));
        source.Want(16, 17);
        Assert.Equal(17, host.Requests[^1].FirstPage);
    }

    [Theory]
    [InlineData("other-kind")]
    [InlineData("other-pages")]
    [InlineData("throws")]
    public void Unusable_answers_count_as_failures(string answer)
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 500));
        source.Want(16, 17);

        if (answer == "throws")
            host.Requests[0].Fail(new IOException("pipe broken"));
        else
            host.Requests[0].Answer(answer == "other-kind"
                ? Layout(17, 16, 500, kind: "presentation")
                : Layout(1, 16, 500));

        Assert.True(source.HasFailed(16));
        Assert.Null(source.PageOrNull(16));
        Assert.Equal(500, source.PageCount);
        Assert.Single(host.Requests);
        Assert.False(source.HasFailed(18));
        source.Want(18, 18);
        Assert.Equal((19, 1), (host.Requests[^1].FirstPage, host.Requests[^1].PageCount));
    }

    [Fact]
    public void Another_file_stops_the_request_and_ignores_its_answer()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 500));
        source.Want(16, 17);
        source.Start("parent-2", Layout(1, 2, 2));

        Assert.True(host.Requests[0].Token.IsCancellationRequested);
        host.Requests[0].Answer(Layout(17, 16, 500));
        Assert.Equal(2, source.PageCount);
        Assert.Null(source.PageOrNull(16));
        Assert.Equal(0, host.Changes);

        source.Clear();
        Assert.Equal(0, source.PageCount);
    }

    [Fact]
    public void Only_a_bounded_number_of_pages_near_the_viewport_stays_loaded()
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 16, 2_000));
        for (int page = 0; page < 400; page++)
        {
            source.Want(page, page);
            if (host.Requests.LastOrDefault() is { IsAnswered: false } request)
                request.Answer(Layout(request.FirstPage, request.PageCount, 2_000));
        }

        int loaded = Enumerable.Range(0, 2_000).Count(index => source.PageOrNull(index) is not null);
        Assert.InRange(loaded, 32, OfficePageSource.MaxLoadedPages);
        Assert.NotNull(source.PageOrNull(399));
        Assert.Null(source.PageOrNull(0));
        source.Want(0, 0);
        Assert.Equal(1, host.Requests[^1].FirstPage);
    }

    [Theory]
    [InlineData("workbook", "parent", 6)]
    [InlineData("document", null, 6)]
    public void Preview_without_follow_up_pages_shows_only_what_it_brought(string kind, string? parent, int expected)
    {
        var host = new FakeHost();
        OfficePageSource source = host.Open(Layout(1, 6, 9, kind: kind), parent);

        source.Want(0, 5);
        Assert.Equal(expected, source.PageCount);
        Assert.Equal(9, source.TotalPageCount);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public void Sizes_come_from_the_page_then_its_run_then_the_document_and_stay_bounded()
    {
        var host = new FakeHost();
        OfficeLayout layout = Layout(1, 1, 5) with
        {
            PageSizes = [new(2, 800, 1_000), new(-3, 1, 1), new(1, double.NaN, 1e9), new(int.MaxValue, 1_000, 800)],
        };
        layout.Pages[0] = layout.Pages[0] with { Width = 500, Height = 600 };
        OfficePageSource source = host.Open(layout);

        Assert.Equal((500, 600), source.SizeOf(0));
        Assert.Equal((800, 1_000), source.SizeOf(1));
        Assert.Equal((96, 10_000), source.SizeOf(2));
        Assert.Equal((1_000, 800), source.SizeOf(4));

        source.Start("parent-2", Layout(1, 1, 3));
        Assert.Equal((816, 1_056), source.SizeOf(2));
    }

    private static OfficeLayout Layout(
        int first, int count, int represented, int? total = null, bool isEstimate = false, string kind = "document")
        => new(kind)
        {
            Width = 816,
            Height = 1_056,
            RepresentedPageCount = represented,
            TotalPageCount = total ?? represented,
            TotalIsEstimate = isEstimate,
            Pages = [.. Enumerable.Range(first, count).Select(static index => new OfficePage($"Page {index}") { Index = index })],
        };

    private sealed class FakeHost
    {
        public List<FakeRequest> Requests { get; } = [];
        public int Changes { get; private set; }

        public OfficePageSource Open(OfficeLayout layout, string? parent = "parent-1")
        {
            var source = new OfficePageSource(
                (_, firstPage, pageCount, token) =>
                {
                    Assert.True(OfficePagesJson.IsValidRequest(firstPage, pageCount));
                    var request = new FakeRequest(firstPage, pageCount, token);
                    Requests.Add(request);
                    return request.Task;
                },
                () => Changes++,
                TimeSpan.Zero);
            source.Start(parent, layout);
            return source;
        }
    }

    // Answers run their continuation at once, like the UI thread that owns the source.
    private sealed class FakeRequest(int firstPage, int pageCount, CancellationToken token)
    {
        private readonly TaskCompletionSource<OfficeLayout?> _answer = new();

        public int FirstPage { get; } = firstPage;
        public int PageCount { get; } = pageCount;
        public CancellationToken Token { get; } = token;
        public Task<OfficeLayout?> Task => _answer.Task;
        public bool IsAnswered => _answer.Task.IsCompleted;

        public void Answer(OfficeLayout? layout) => _answer.SetResult(layout);

        public void Fail(Exception error) => _answer.SetException(error);
    }
}
