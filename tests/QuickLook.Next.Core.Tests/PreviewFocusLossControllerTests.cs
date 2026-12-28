using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewFocusLossControllerTests
{
    private readonly PreviewSession _session = new();
    private readonly Queue<Action> _queue = new();
    private PreviewFocusState _state = new(true, true, false, false);
    private int _closes;

    private PreviewFocusLossController CreateController(Func<Action, bool>? enqueue = null)
        => new(_session, enqueue ?? Enqueue, () => _state, () => _closes++);

    private bool Enqueue(Action action)
    {
        _queue.Enqueue(action);
        return true;
    }

    [Fact]
    public void Repeated_deactivation_queues_one_check_and_reactivation_cancels_close()
    {
        var controller = CreateController();
        controller.OnActivationChanged(false);
        controller.OnActivationChanged(false);
        Assert.Single(_queue);
        controller.OnActivationChanged(true);
        _queue.Dequeue()();
        Assert.Equal(0, _closes);
    }

    [Fact]
    public void Pin_is_checked_at_dispatch_and_unpin_restores_normal_deactivation()
    {
        var controller = CreateController();
        controller.OnActivationChanged(false);
        _state = _state with { Pinned = true };
        _queue.Dequeue()();
        Assert.Equal(0, _closes);
        controller.OnActivationChanged(true);
        _state = _state with { Pinned = false };
        controller.OnActivationChanged(false);
        _queue.Dequeue()();
        Assert.Equal(1, _closes);
    }

    [Fact]
    public void Owned_window_opening_before_dispatch_prevents_close()
    {
        var controller = CreateController();
        controller.OnActivationChanged(false);
        _state = _state with { OwnedWindowOpen = true };
        _queue.Dequeue()();
        Assert.Equal(0, _closes);
    }

    [Fact]
    public void Stale_deactivation_cannot_close_the_next_preview()
    {
        var controller = CreateController();
        controller.OnActivationChanged(false);
        _session.Begin("next.txt", PreviewNavigationSource.ExplorerSwitch);
        _queue.Dequeue()();
        Assert.Equal(0, _closes);
    }

    [Fact]
    public void New_preview_can_lose_focus_while_an_older_check_is_queued()
    {
        var controller = CreateController();
        controller.OnActivationChanged(false);
        _session.Begin("next.txt", PreviewNavigationSource.ExplorerSwitch);
        controller.OnActivationChanged(true);
        controller.OnActivationChanged(false);
        _queue.Dequeue()();
        Assert.Equal(0, _closes);
        Assert.Single(_queue);
        _queue.Dequeue()();
        Assert.Equal(1, _closes);
    }

    [Fact]
    public void Rejected_enqueue_does_not_block_a_later_deactivation()
    {
        int attempts = 0;
        var controller = CreateController(action => ++attempts > 1 && Enqueue(action));
        controller.OnActivationChanged(false);
        controller.OnActivationChanged(false);
        Assert.Single(_queue);
        _queue.Dequeue()();
        Assert.Equal(1, _closes);
    }
}
