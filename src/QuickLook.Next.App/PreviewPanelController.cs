using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace QuickLook.Next.App;

internal sealed class PreviewPanelController
{
    private readonly FrameworkElement _imagePanes;
    private readonly FrameworkElement _previewRoot;
    private readonly FrameworkElement _animatedImagePreviewRoot;
    private readonly FrameworkElement _pdfScrollViewer;
    private readonly FrameworkElement _pagerBar;
    private readonly FrameworkElement _pdfSearchBar;
    private readonly FrameworkElement _pdfDocumentStatePanel;
    private readonly FrameworkElement _textPreviewContainer;
    private readonly FrameworkElement _fileCard;
    private readonly FrameworkElement _tableScrollViewer;
    private readonly FrameworkElement _officeScrollViewer;
    private readonly FrameworkElement _officeCoveragePanel;
    private readonly FrameworkElement _mediaPreviewElement;
    private readonly FrameworkElement _listingPanel;
    private readonly FrameworkElement _errorPanel;
    private readonly FrameworkElement _previewInfoRail;
    private readonly FrameworkElement _imagePreviewToolbar;
    private readonly FrameworkElement _imageFilmstrip;
    private readonly Panel _officePagesPanel;

    public PreviewPanelController(
        FrameworkElement imagePanes,
        FrameworkElement previewRoot,
        FrameworkElement animatedImagePreviewRoot,
        FrameworkElement pdfScrollViewer,
        FrameworkElement pagerBar,
        FrameworkElement pdfSearchBar,
        FrameworkElement pdfDocumentStatePanel,
        FrameworkElement textPreviewContainer,
        FrameworkElement fileCard,
        FrameworkElement tableScrollViewer,
        FrameworkElement officeScrollViewer,
        FrameworkElement officeCoveragePanel,
        FrameworkElement mediaPreviewElement,
        FrameworkElement listingPanel,
        FrameworkElement errorPanel,
        FrameworkElement previewInfoRail,
        FrameworkElement imagePreviewToolbar,
        FrameworkElement imageFilmstrip,
        Panel officePagesPanel)
    {
        _imagePanes = imagePanes;
        _previewRoot = previewRoot;
        _animatedImagePreviewRoot = animatedImagePreviewRoot;
        _pdfScrollViewer = pdfScrollViewer;
        _pagerBar = pagerBar;
        _pdfSearchBar = pdfSearchBar;
        _pdfDocumentStatePanel = pdfDocumentStatePanel;
        _textPreviewContainer = textPreviewContainer;
        _fileCard = fileCard;
        _tableScrollViewer = tableScrollViewer;
        _officeScrollViewer = officeScrollViewer;
        _officeCoveragePanel = officeCoveragePanel;
        _mediaPreviewElement = mediaPreviewElement;
        _listingPanel = listingPanel;
        _errorPanel = errorPanel;
        _previewInfoRail = previewInfoRail;
        _imagePreviewToolbar = imagePreviewToolbar;
        _imageFilmstrip = imageFilmstrip;
        _officePagesPanel = officePagesPanel;
    }

    private void HideAllCorePanels()
    {
        _previewRoot.Visibility = Visibility.Collapsed;
        _animatedImagePreviewRoot.Visibility = Visibility.Collapsed;
        _pdfScrollViewer.Visibility = Visibility.Collapsed;
        _pagerBar.Visibility = Visibility.Collapsed;
        _pdfSearchBar.Visibility = Visibility.Collapsed;
        _pdfDocumentStatePanel.Visibility = Visibility.Collapsed;
        _textPreviewContainer.Visibility = Visibility.Collapsed;
        _fileCard.Visibility = Visibility.Collapsed;
        _tableScrollViewer.Visibility = Visibility.Collapsed;
        _officeScrollViewer.Visibility = Visibility.Collapsed;
        _officeCoveragePanel.Visibility = Visibility.Collapsed;
        _mediaPreviewElement.Visibility = Visibility.Collapsed;
        _listingPanel.Visibility = Visibility.Collapsed;
    }

    public void ShowError()
    {
        HideAllCorePanels();
        _errorPanel.Visibility = Visibility.Visible;
    }

    public void HideError()
    {
        _errorPanel.Visibility = Visibility.Collapsed;
    }

    public void Show(PreviewRenderer renderer)
    {
        HideAllCorePanels();
        FrameworkElement panel = renderer switch
        {
            PreviewRenderer.Raster => _previewRoot,
            PreviewRenderer.Pdf => _pdfScrollViewer,
            PreviewRenderer.Text => _textPreviewContainer,
            PreviewRenderer.Card => _fileCard,
            PreviewRenderer.Table => _tableScrollViewer,
            PreviewRenderer.Office => _officeScrollViewer,
            PreviewRenderer.Media => _mediaPreviewElement,
            PreviewRenderer.Listing => _listingPanel,
            _ => throw new ArgumentOutOfRangeException(nameof(renderer)),
        };
        panel.Visibility = Visibility.Visible;
        if (renderer == PreviewRenderer.Pdf)
            _pagerBar.Visibility = Visibility.Visible;
    }

    public void ShowAnimatedImage()
    {
        HideAllCorePanels();
        _animatedImagePreviewRoot.Visibility = Visibility.Visible;
    }

    public void ApplyRasterLayout(bool show, bool compact, bool compactRailOpen, bool slideshow = false)
    {
        if (slideshow)
        {
            _imagePanes.Margin = _animatedImagePreviewRoot.Margin = new Thickness(0);
            _imagePreviewToolbar.Visibility = _previewInfoRail.Visibility = _imageFilmstrip.Visibility = Visibility.Collapsed;
            return;
        }
        const double ContentMargin = PreviewWindowBounds.ContentMargin;
        const double ToolbarClearance = 82;
        bool showPreviewInfoRail = !compact || compactRailOpen;
        double rightMargin = PreviewWindowBounds.RasterRightMargin(show, compact);
        double bottomMargin = show ? PreviewWindowBounds.ToolbarHeight : ContentMargin;
        _imagePanes.Margin = new Thickness(ContentMargin, 0, rightMargin, bottomMargin);
        _animatedImagePreviewRoot.Margin = _imagePanes.Margin;
        _imagePreviewToolbar.Margin = new Thickness(ContentMargin, 0, rightMargin, ContentMargin);
        _imageFilmstrip.Margin = new Thickness(ContentMargin, 0, rightMargin, 78);
        // A docked rail ends level with the toolbar beside it; a compact one opens above it.
        _previewInfoRail.Margin = new Thickness(0, 0, ContentMargin, compact ? ToolbarClearance : ContentMargin);
        _previewInfoRail.Visibility = show && showPreviewInfoRail ? Visibility.Visible : Visibility.Collapsed;
        _imagePreviewToolbar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
            _imageFilmstrip.Visibility = Visibility.Collapsed;
    }

    public void ResetChromeVisibility() => ApplyRasterLayout(false, false, false);

    public void ResetPreviewState()
    {
        Show(PreviewRenderer.Raster); // Default state before content loads
        ResetChromeVisibility();
        HideError();
        _officePagesPanel.Children.Clear();
    }
}
