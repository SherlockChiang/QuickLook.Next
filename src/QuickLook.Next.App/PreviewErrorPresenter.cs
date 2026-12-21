using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace QuickLook.Next.App;

internal sealed class PreviewErrorPresenter(
    PreviewErrorController errors,
    Action<string, string> showChrome,
    TextBlock messageText,
    StackPanel actions,
    Button retry,
    Button openFile)
{
    public bool TryShow(PreviewSessionSnapshot session, PreviewFailure failure, string? phase)
    {
        if (!errors.TryBind(session, failure, phase, out PreviewErrorContext context))
            return false;

        var (title, message) = UiStrings.PreviewFailureText(failure);
        messageText.Text = message;
        actions.Visibility = Visibility.Visible;
        retry.Visibility = context.CanRetry ? Visibility.Visible : Visibility.Collapsed;
        showChrome(title, message);
        actions.DispatcherQueue.TryEnqueue(() =>
        {
            // Explorer follow-up must keep keyboard focus, even if the error is still current.
            if (!errors.CanFocus(context) || actions.Visibility != Visibility.Visible)
                return;
            (context.CanRetry ? retry : openFile).Focus(FocusState.Programmatic);
        });
        return true;
    }
}
