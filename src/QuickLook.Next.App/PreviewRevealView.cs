using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace QuickLook.Next.App;

internal sealed class PreviewRevealView(
    PreviewSession session,
    PreviewAppearanceController appearance,
    FrameworkElement PreviewContentHost,
    FrameworkElement ErrorPanel,
    TextBlock ErrorText,
    ProgressRing LoadingRing,
    TextBlock StatusText)
{
    private bool _keepsContent;

    /// <param name="keepContent">What is shown stays until the new content replaces it.</param>
    public void BeginTransition(bool keepContent = false)
    {
        _keepsContent = keepContent;
        PreviewContentHost.IsHitTestVisible = false;
        if (keepContent)
            return;
        PreviewContentHost.Opacity = 0;
        ErrorPanel.Visibility = Visibility.Collapsed;
        LoadingRing.Visibility = Visibility.Visible;
        LoadingRing.IsActive = true;
    }

    public void AnnounceLoading()
    {
        AnnounceLifecycle(
            LoadingRing,
            StatusText.Text,
            AutomationNotificationKind.Other,
            AutomationNotificationProcessing.MostRecent);
    }

    public void StopLoading()
    {
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
    }

    public void RestoreOpacity() => PreviewContentHost.Opacity = 1;

    public void Reset()
    {
        StopLoading();
        ErrorPanel.Visibility = Visibility.Collapsed;
        PreviewContentHost.Opacity = 1;
        PreviewContentHost.IsHitTestVisible = true;
    }

    public void ShowContent(bool finalContent)
    {
        FadeInContent();
        bool isError = ErrorPanel.Visibility == Visibility.Visible;
        switch (PreviewRevealPolicy.ResolveAnnouncement(finalContent, isError))
        {
            case PreviewRevealAnnouncement.Completed:
                AnnounceLifecycle(
                    PreviewContentHost,
                    UiStrings.PreviewReadyAnnouncement,
                    AutomationNotificationKind.ActionCompleted,
                    AutomationNotificationProcessing.MostRecent);
                break;
            case PreviewRevealAnnouncement.Aborted:
                AnnounceLifecycle(
                    ErrorText,
                    ErrorText.Text,
                    AutomationNotificationKind.ActionAborted,
                    AutomationNotificationProcessing.ImportantMostRecent);
                break;
            default:
                AnnounceLifecycle(
                    PreviewContentHost,
                    StatusText.Text,
                    AutomationNotificationKind.Other,
                    AutomationNotificationProcessing.MostRecent);
                break;
        }
    }

    public void AnnounceLifecycle(
        FrameworkElement element,
        string message,
        AutomationNotificationKind kind,
        AutomationNotificationProcessing processing)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        int generation = session.Generation;
        PreviewContentHost.DispatcherQueue.TryEnqueue(() =>
        {
            if (session.Generation != generation)
                return;
            AutomationPeer? peer = FrameworkElementAutomationPeer.FromElement(element)
                ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
            peer?.RaiseNotificationEvent(
                kind,
                processing,
                message,
                "preview.lifecycle");
        });
    }

    private void FadeInContent()
    {
        PreviewContentHost.Opacity = 1;
        PreviewContentHost.IsHitTestVisible = true;
        bool replaced = _keepsContent;
        _keepsContent = false;
        if (replaced || appearance.PrefersReducedMotion)
            return;

        var visual = ElementCompositionPreview.GetElementVisual(PreviewContentHost);
        var compositor = visual.Compositor;
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0f, 0f);
        animation.InsertKeyFrame(
            1f,
            1f,
            compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.1f, 0.9f),
                new Vector2(0.2f, 1f)));
        animation.Duration = TimeSpan.FromMilliseconds(110);
        visual.StartAnimation("Opacity", animation);
    }
}
