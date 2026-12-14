using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewSearchController(
    PreviewSession session,
    PdfTextController pdfTextController,
    Func<TextPreviewPresenter?> getTextPresenter,
    Func<PdfPreviewPresenter?> getPdfPresenter,
    Action<FrameworkElement, string, AutomationNotificationKind, AutomationNotificationProcessing> announceLifecycle,
    FrameworkElement TextPreviewContainer,
    Border TextSearchBar,
    TextBox TextSearchBox,
    TextBlock TextSearchCountText,
    Button TextSearchPreviousButton,
    Button TextSearchNextButton,
    FrameworkElement MarkdownListView,
    FrameworkElement TextListView,
    FrameworkElement TextPreviewBlock,
    FrameworkElement PdfScrollViewer,
    Border PdfSearchBar,
    TextBox PdfSearchBox,
    TextBlock PdfSearchCountText,
    Button PdfSearchPreviousButton,
    Button PdfSearchNextButton,
    ProgressRing PdfSearchProgressRing,
    TextBlock PdfSearchStatusText,
    Button PdfCopyPageTextButton)
{
    private bool _suppressTextSearchTextChanged;
    private bool _suppressPdfSearchTextChanged;

    public void OpenPdfSearch()
    {
        if (PdfScrollViewer.Visibility != Visibility.Visible)
            return;

        PdfSearchBar.Visibility = Visibility.Visible;
        PdfSearchBox.Focus(FocusState.Programmatic);
        PdfSearchBox.SelectAll();
        ApplyPdfSearchState(pdfTextController.SetSearchQuery(PdfSearchBox.Text));
        _ = EnsurePdfSearchLoadedAsync(navigateCurrent: true);
    }

    public async Task<bool> EnsurePdfSearchLoadedAsync(bool navigateCurrent)
    {
        int generation = session.Generation;
        CancellationToken cancellationToken = session.Token;
        Task<PdfTextSearchState> loadTask = pdfTextController.EnsureLoadedAsync(cancellationToken);
        ApplyPdfSearchState(pdfTextController.State);
        PdfTextSearchState state = await loadTask;
        if (!session.IsCurrent(generation, cancellationToken)
            || PdfScrollViewer.Visibility != Visibility.Visible)
        {
            return false;
        }

        state = pdfTextController.SetSearchQuery(PdfSearchBox.Text);
        ApplyPdfSearchState(state);
        if (navigateCurrent)
            NavigateToPdfSearchMatch(state);
        return true;
    }

    public void OnPdfSearchTextChanged()
    {
        if (_suppressPdfSearchTextChanged)
            return;

        PdfTextSearchState state = pdfTextController.SetSearchQuery(PdfSearchBox.Text);
        ApplyPdfSearchState(state);
        NavigateToPdfSearchMatch(state);
    }

    public void MovePdfSearch(int delta)
    {
        PdfTextSearchState state = pdfTextController.MoveSearch(delta);
        ApplyPdfSearchState(state);
        NavigateToPdfSearchMatch(state);
    }

    private void NavigateToPdfSearchMatch(PdfTextSearchState state)
    {
        if (state.PageIndex >= 0)
            getPdfPresenter()?.GoToPage(state.PageIndex);
    }

    public async Task CopyPdfPageTextAsync()
    {
        try
        {
            if (!await EnsurePdfSearchLoadedAsync(navigateCurrent: false))
                return;
            int pageIndex = getPdfPresenter()?.CurrentPageIndex ?? -1;
            string? text = pdfTextController.GetPageText(pageIndex);
            if (text is null)
            {
                PdfSearchStatusText.Text = UiStrings.PdfPageTextUnavailable;
                PdfSearchStatusText.Visibility = Visibility.Visible;
                return;
            }

            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            PdfSearchStatusText.Text = UiStrings.PdfPageTextCopied;
            PdfSearchStatusText.Visibility = Visibility.Visible;
            announceLifecycle(
                PdfSearchBar,
                UiStrings.PdfPageTextCopied,
                AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.ImportantMostRecent);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagLog.Write("App", "PDF page text copy failed: " + ex.Message);
            PdfSearchStatusText.Text = UiStrings.PdfSearchFailed;
            PdfSearchStatusText.Visibility = Visibility.Visible;
        }
    }

    public void OnPdfSearchBoxKeyDown(KeyRoutedEventArgs e, bool shiftDown)
    {
        if (e.Key == VirtualKey.Enter)
        {
            MovePdfSearch(shiftDown ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            ClosePdfSearch();
            e.Handled = true;
        }
    }

    public void ClosePdfSearch()
    {
        PdfSearchBar.Visibility = Visibility.Collapsed;
        _suppressPdfSearchTextChanged = true;
        try
        {
            PdfSearchBox.Text = "";
        }
        finally
        {
            _suppressPdfSearchTextChanged = false;
        }
        ApplyPdfSearchState(pdfTextController.ClearSearch());
        PdfScrollViewer.Focus(FocusState.Programmatic);
    }

    public void ResetPdfSearchUi()
    {
        PdfSearchBar.Visibility = Visibility.Collapsed;
        _suppressPdfSearchTextChanged = true;
        try
        {
            PdfSearchBox.Text = "";
        }
        finally
        {
            _suppressPdfSearchTextChanged = false;
        }
        pdfTextController.Clear();
        ApplyPdfSearchState(pdfTextController.State);
    }

    public void ApplyPdfSearchState(PdfTextSearchState state)
    {
        PdfSearchCountText.Text = UiStrings.Format(
            UiStrings.TextSearchCountFormat,
            state.Current,
            state.Count);
        bool hasMatches = state.Count > 0;
        PdfSearchPreviousButton.IsEnabled = hasMatches;
        PdfSearchNextButton.IsEnabled = hasMatches;
        PdfSearchProgressRing.IsActive = state.LoadStatus == PdfTextLoadStatus.Loading;
        PdfSearchProgressRing.Visibility = PdfSearchProgressRing.IsActive
            ? Visibility.Visible
            : Visibility.Collapsed;
        PdfCopyPageTextButton.IsEnabled = getPdfPresenter() is { } presenter
            && pdfTextController.GetPageText(presenter.CurrentPageIndex) is not null;

        string status = state.LoadStatus switch
        {
            PdfTextLoadStatus.Unavailable => UiStrings.PdfSearchUnavailable,
            PdfTextLoadStatus.Loading => UiStrings.PdfSearchLoading,
            PdfTextLoadStatus.Ready when state.Truncated => UiStrings.PdfSearchTruncated,
            PdfTextLoadStatus.Partial => UiStrings.Format(UiStrings.PdfSearchPartialFormat, state.FailedPages),
            PdfTextLoadStatus.NoText => UiStrings.PdfSearchNoText,
            PdfTextLoadStatus.Encrypted => UiStrings.PdfSearchEncrypted,
            PdfTextLoadStatus.Failed => UiStrings.PdfSearchFailed,
            _ => "",
        };
        PdfSearchStatusText.Text = status;
        PdfSearchStatusText.Visibility = string.IsNullOrEmpty(status)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    public void OpenTextSearch()
    {
        if (TextPreviewContainer.Visibility != Visibility.Visible || getTextPresenter() is not { } textPresenter)
            return;

        TextSearchBar.Visibility = Visibility.Visible;
        TextSearchBox.Focus(FocusState.Programmatic);
        TextSearchBox.SelectAll();
        ApplyTextSearchState(textPresenter.SetSearchQuery(TextSearchBox.Text));
    }

    public void OnTextSearchTextChanged()
    {
        if (_suppressTextSearchTextChanged || getTextPresenter() is not { } textPresenter)
            return;

        ApplyTextSearchState(textPresenter.SetSearchQuery(TextSearchBox.Text));
    }

    public void MoveTextSearch(int delta)
    {
        if (getTextPresenter() is { } textPresenter)
            ApplyTextSearchState(textPresenter.MoveSearch(delta));
    }

    public void OnTextSearchBoxKeyDown(KeyRoutedEventArgs e, bool shiftDown)
    {
        if (e.Key == VirtualKey.Enter)
        {
            MoveTextSearch(shiftDown ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            CloseTextSearch();
            e.Handled = true;
        }
    }

    public void CloseTextSearch()
    {
        TextSearchBar.Visibility = Visibility.Collapsed;
        _suppressTextSearchTextChanged = true;
        try
        {
            TextSearchBox.Text = "";
        }
        finally
        {
            _suppressTextSearchTextChanged = false;
        }

        ApplyTextSearchState(getTextPresenter()?.ClearSearch() ?? default);
        FocusTextPreviewContent();
    }

    public void ResetTextSearchUi()
    {
        TextSearchBar.Visibility = Visibility.Collapsed;
        _suppressTextSearchTextChanged = true;
        try
        {
            TextSearchBox.Text = "";
        }
        finally
        {
            _suppressTextSearchTextChanged = false;
        }
        ApplyTextSearchState(default);
    }

    public void ApplyTextSearchState(TextSearchState state)
    {
        TextSearchCountText.Text = UiStrings.Format(UiStrings.TextSearchCountFormat, state.Current, state.Count);
        bool hasMatches = state.Count > 0;
        TextSearchPreviousButton.IsEnabled = hasMatches;
        TextSearchNextButton.IsEnabled = hasMatches;
    }

    private void FocusTextPreviewContent()
    {
        FrameworkElement focusTarget = MarkdownListView.Visibility == Visibility.Visible
            ? MarkdownListView
            : TextListView.Visibility == Visibility.Visible
                ? TextListView
                : TextPreviewBlock;
        focusTarget.Focus(FocusState.Programmatic);
    }
}
