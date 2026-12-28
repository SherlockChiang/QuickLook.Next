using Xunit;

namespace QuickLook.Next.App;

public sealed class PdfThumbnailLoaderTests
{
    private readonly List<int> _asked = [];
    private readonly Dictionary<int, string> _shown = [];
    private readonly Queue<TaskCompletionSource<string?>> _answers = [];
    private readonly PdfThumbnailLoader<string> _loader;
    private (int First, int Last) _view = (0, 2);
    private CancellationToken _token;

    public PdfThumbnailLoaderTests()
        => _loader = new PdfThumbnailLoader<string>(
            (page, token) =>
            {
                _asked.Add(page);
                _token = token;
                var answer = new TaskCompletionSource<string?>();
                _answers.Enqueue(answer);
                return answer.Task;
            },
            (page, picture) =>
            {
                if (picture is null)
                    _shown.Remove(page);
                else
                    _shown[page] = picture;
            },
            () => _view);

    private void Begin(params int[] pages)
    {
        _loader.Begin();
        foreach (int page in pages)
            _loader.Want(page);
        _loader.Update();
    }

    private void Answer(string? picture = "picture") => _answers.Dequeue().SetResult(picture);

    [Fact]
    public void Pages_in_view_come_first_and_one_at_a_time()
    {
        _view = (10, 12);
        Begin(8, 9, 10, 11, 12, 13, 14);
        Assert.Equal([10], _asked);
        _loader.Update();
        Assert.Equal([10], _asked);

        for (int count = 0; count < 7; count++)
            Answer();
        Assert.Equal([10, 11, 12, 9, 13, 8, 14], _asked);
        Assert.Equal(7, _shown.Count);
    }

    [Fact]
    public void Scrolling_changes_what_comes_next()
    {
        Begin(0, 1, 2, 3);
        _view = (50, 51);
        foreach (int page in new[] { 0, 1, 2, 3 })
            _loader.Release(page);
        _loader.Want(50);
        _loader.Want(51);
        Answer();
        Answer();
        Answer();
        Assert.Equal([0, 50, 51], _asked);
        Assert.Empty(_answers);
    }

    [Fact]
    public void A_page_that_cannot_be_drawn_is_not_asked_for_again()
    {
        Begin(0, 1);
        Answer(null);
        Answer();
        _loader.Release(0);
        _loader.Want(0);
        _loader.Update();
        Assert.Equal([0, 1], _asked);
        Assert.Equal([1], _shown.Keys);
    }

    [Fact]
    public void A_lost_host_is_asked_again_only_later()
    {
        Begin(0, 1);
        _answers.Dequeue().SetException(new InvalidOperationException());
        Assert.Equal([0], _asked);

        _loader.Update();
        Answer();
        Answer();
        Assert.Equal([0, 0, 1], _asked);
        Assert.Equal(2, _shown.Count);
    }

    [Fact]
    public void A_page_that_had_to_wait_too_long_is_tried_again()
    {
        Begin(0);
        _answers.Dequeue().SetException(new TimeoutException());
        Answer();
        Assert.Equal([0, 0], _asked);
        Assert.Equal([0], _shown.Keys);
    }

    [Fact]
    public void A_late_picture_of_the_previous_document_is_dropped()
    {
        Begin(0, 1);
        CancellationToken previous = _token;
        Begin(0);
        Assert.True(previous.IsCancellationRequested);
        Answer("previous");
        Assert.Empty(_shown);
        Answer("next");
        Assert.Equal("next", _shown[0]);
        Assert.Equal([0, 0], _asked);

        _loader.End();
        _loader.Want(1);
        _loader.Update();
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public void Only_a_bounded_number_of_pictures_stays()
    {
        const int Pages = PdfThumbnailLoader<string>.MaxKept + 20;
        _loader.Begin();
        for (int page = 0; page < Pages; page++)
        {
            _view = (page, page);
            _loader.Want(page);
            _loader.Update();
            Answer();
            // The first page stays in the list.
            if (page > 0)
                _loader.Release(page);
        }
        Assert.Equal(PdfThumbnailLoader<string>.MaxKept, _shown.Count);
        Assert.Contains(0, _shown.Keys);
        Assert.DoesNotContain(1, _shown.Keys);
        Assert.Contains(Pages - 1, _shown.Keys);

        // A page that comes back is drawn again.
        _loader.Want(1);
        _loader.Update();
        Answer();
        Assert.Equal(1, _asked[^1]);
        Assert.Contains(1, _shown.Keys);
    }

    [Fact]
    public void Another_display_scale_draws_the_listed_pages_again()
    {
        Begin(0, 1);
        Answer();
        Answer();
        _loader.Release(1);
        _loader.Redraw();
        // What is in the list stays until there is a new picture.
        Assert.Equal([0], _shown.Keys);
        _loader.Update();
        Answer("sharp");
        Assert.Equal([0, 1, 0], _asked);
        Assert.Equal("sharp", _shown[0]);
    }
}
