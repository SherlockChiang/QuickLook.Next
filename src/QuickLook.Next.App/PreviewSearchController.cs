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
    TextPreviewPresenter textPresenter,
    PdfPreviewPresenter pdfPresenter,
    Action<FrameworkElement, string, AutomationNotificationKind, AutomationNotificationProcessing> announceLifecycle,
    PreviewSearchBar textBar,
    PreviewSearchBar pdfBar,
    ProgressRing PdfSearchProgressRing,
    TextBlock PdfSearchStatusText,
    Button PdfCopyPageTextButton,
    PdfMatchPreview matchPreview,
    PdfSearchHighlights highlights)
{
    public bool TextPreviewVisible => textPresenter.IsVisible;
    public bool PdfPreviewVisible => pdfPresenter.IsVisible;
    public bool TextSearchOpen => textBar.IsOpen;
    public bool PdfSearchOpen => pdfBar.IsOpen;
    public bool IsPdfSearchBox(object? element) => pdfBar.IsQueryBox(element);

    public void AttachPdfLayout(FrameworkElement content, FrameworkElement pager, PdfSidePanel side)
    {
        // Account for the details rail, DPI and translated labels using actual content sizes.
        Border search = pdfBar.Root;
        Thickness inset = search.Margin;
        content.SizeChanged += ArrangeSearch;
        pager.SizeChanged += ArrangeSearch;
        search.SizeChanged += ArrangeSearch;
        pager.RegisterPropertyChangedCallback(FrameworkElement.MarginProperty, (_, _) => Arrange());
        search.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Arrange());

        void ArrangeSearch(object sender, SizeChangedEventArgs args) => Arrange();

        void Arrange()
        {
            if (!pdfBar.IsOpen || content.ActualWidth <= 0)
            {
                side.ReserveSearchHeight(0);
                return;
            }

            double width = Math.Min(search.MaxWidth, Math.Max(0, content.ActualWidth - inset.Left - inset.Right));
            if (search.Width != width)
                search.Width = width;
            double pagerRight = pager.Margin.Left + pager.ActualWidth;
            double searchLeft = content.ActualWidth - inset.Right - width;
            double top = pager.Visibility == Visibility.Visible && searchLeft < pagerRight + 8
                ? pager.Margin.Top + pager.ActualHeight + 8
                : inset.Top;
            if (search.Margin.Top != top)
                search.Margin = new Thickness(inset.Left, top, inset.Right, inset.Bottom);
            double available = Math.Max(0, content.ActualHeight - 100);
            side.ReserveSearchHeight(Math.Min(available, top + search.ActualHeight + 8));
        }
    }

    public void Attach()
    {
        ApplyTextSearchState(default);
        ApplyPdfSearchState(pdfTextController.State);
        pdfPresenter.CurrentPageChanged += _ => ApplyPdfSearchState(pdfTextController.State);
    }

    public void OpenPdfSearch()
    {
        if (!PdfPreviewVisible)
            return;

        pdfBar.Open();
        ApplyPdfSearchState(pdfTextController.SetSearchQuery(pdfBar.Query));
        _ = EnsurePdfSearchLoadedAsync(navigateCurrent: true);
    }

    private async Task<bool> EnsurePdfSearchLoadedAsync(bool navigateCurrent)
    {
        int generation = session.Generation;
        CancellationToken cancellationToken = session.Token;
        Task<PdfTextSearchState> loadTask = pdfTextController.EnsureLoadedAsync(cancellationToken);
        ApplyPdfSearchState(pdfTextController.State);
        try
        {
            await loadTask;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        if (!session.IsCurrent(generation, cancellationToken)
            || !PdfPreviewVisible || !pdfBar.IsOpen)
        {
            return false;
        }

        PdfTextSearchState state = pdfTextController.SetSearchQuery(pdfBar.Query);
        ApplyPdfSearchState(state);
        if (navigateCurrent)
            NavigateToPdfSearchMatch(state);
        return true;
    }

    public void OnPdfSearchTextChanged()
    {
        if (pdfBar.IsClearing)
            return;

        PdfTextSearchState state = pdfTextController.SetSearchQuery(pdfBar.Query);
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
        if (pdfBar.IsOpen && state.PageIndex >= 0 && !highlights.Navigate()
            && state.PageIndex != pdfPresenter.CurrentPageIndex)
            pdfPresenter.GoToPage(state.PageIndex, animate: false);
    }

    public async Task CopyPdfPageTextAsync()
    {
        try
        {
            if (!await EnsurePdfSearchLoadedAsync(navigateCurrent: false))
                return;
            int pageIndex = pdfPresenter.CurrentPageIndex;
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
                pdfBar.Root,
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
        pdfBar.Close();
        ApplyPdfSearchState(pdfTextController.ClearSearch());
        pdfPresenter.FocusContent();
    }

    public void ResetPdfSearchUi()
    {
        pdfBar.Close();
        pdfTextController.Clear();
        ApplyPdfSearchState(pdfTextController.State);
    }

    private void ApplyPdfSearchState(PdfTextSearchState state)
    {
        if (!pdfBar.IsOpen || state.Count == 0)
            highlights.Clear();
        pdfBar.ApplyMatches(state.Current, state.Count);
        matchPreview.Show(pdfBar.IsOpen ? pdfTextController.CurrentExcerpt() : null);
        PdfSearchProgressRing.IsActive = state.LoadStatus == PdfTextLoadStatus.Loading;
        PdfSearchProgressRing.Visibility = PdfSearchProgressRing.IsActive
            ? Visibility.Visible
            : Visibility.Collapsed;
        PdfCopyPageTextButton.IsEnabled = pdfTextController.GetPageText(pdfPresenter.CurrentPageIndex) is not null;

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
        if (!TextPreviewVisible)
            return;

        textBar.Open();
        ApplyTextSearchState(textPresenter.SetSearchQuery(textBar.Query));
    }

    public void OnTextSearchTextChanged()
    {
        if (textBar.IsClearing)
            return;

        ApplyTextSearchState(textPresenter.SetSearchQuery(textBar.Query));
    }

    public void MoveTextSearch(int delta)
    {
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
        textBar.Close();
        ApplyTextSearchState(textPresenter.ClearSearch());
        textPresenter.FocusContent();
    }

    public void ResetTextSearchUi()
    {
        textBar.Close();
        ApplyTextSearchState(default);
    }

    private void ApplyTextSearchState(TextSearchState state)
        => textBar.ApplyMatches(state.Current, state.Count);
}
