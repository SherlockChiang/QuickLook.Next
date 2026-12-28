using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal readonly record struct PreviewFocusState(
    bool CloseOnFocusLoss, bool PreviewVisible, bool ModalDialogOpen, bool OwnedWindowOpen, bool Pinned = false);

internal sealed class PreviewFocusLossController(
    PreviewSession session,
    Func<Action, bool> enqueueLowPriority,
    Func<PreviewFocusState> readState,
    Action queueCloseIntent)
{
    private bool _active;
    private int? _pendingGeneration;

    public void OnActivationChanged(bool active)
    {
        _active = active;
        int generation = session.Generation;
        if (active || _pendingGeneration == generation)
            return;

        // A queued check for the previous preview must not suppress this preview's deactivation.
        _pendingGeneration = generation;
        if (!enqueueLowPriority(() => ConfirmFocusLoss(generation)))
            _pendingGeneration = null;
    }

    private void ConfirmFocusLoss(int generation)
    {
        if (_pendingGeneration != generation)
            return;
        _pendingGeneration = null;
        if (session.Generation != generation)
            return;

        PreviewFocusState state = readState();
        if (state.Pinned || !PreviewWindowPolicy.ShouldCloseAfterDeactivation(
                state.CloseOnFocusLoss, state.PreviewVisible, _active, state.ModalDialogOpen, state.OwnedWindowOpen))
            return;

        DiagLog.Write("App", "preview close after confirmed focus loss");
        queueCloseIntent();
    }
}
