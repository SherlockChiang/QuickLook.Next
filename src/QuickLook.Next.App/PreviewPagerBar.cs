using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace QuickLook.Next.App;

/// <summary>The page bar above PDF, Word and PowerPoint previews. The open preview owns it.</summary>
internal sealed class PreviewPagerBar(
    Border bar,
    FrameworkElement turnGroup,
    Button previousButton,
    Button nextButton,
    PageJumpButton pageIndicator,
    FrameworkElement zoomGroup,
    Button zoomResetButton)
{
    private const double MinIndicatorWidth = 62;
    private const double IndicatorCharacterWidth = 7;
    // The bar's left margin, border and padding, and both buttons with their spacing.
    private const double ChromeWidth = 132;
    private const double LeftMargin = 26;
    // The zoom buttons with their spacing.
    private const double ZoomWidth = 154;
    private bool _showsZoom;
    private double _room = double.PositiveInfinity;

    /// <summary>Where the bar ends, from the left edge of the preview.</summary>
    public double Right => ChromeWidth + pageIndicator.MinWidth;

    /// <summary>Whether the open document has pages to turn.</summary>
    public bool IsVisible
    {
        get => bar.Visibility == Visibility.Visible;
        set
        {
            if (!value)
                pageIndicator.Reset();
            bar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public bool TryOpenJump() => IsVisible && pageIndicator.TryOpen();

    public bool TryDismissJump() => pageIndicator.Dismiss();

    /// <summary>Whether the pages can be zoomed.</summary>
    public bool ShowsZoom
    {
        set
        {
            _showsZoom = value;
            ArrangeZoom();
        }
    }

    /// <summary>
    /// Room for turning pages and zooming. The zoom buttons give way first, as the wheel and the keys
    /// zoom as well.
    /// </summary>
    public double Room
    {
        set
        {
            _room = value;
            ArrangeZoom();
        }
    }

    private void ArrangeZoom()
        => zoomGroup.Visibility = _showsZoom && Right - LeftMargin + ZoomWidth <= _room
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>Shows how large the page is compared with its printed size, or that it fits the window.</summary>
    public void UpdateZoom(double? scale)
    {
        string text = scale is { } value ? $"{value * 100:0}%" : UiStrings.FitZoom;
        if (zoomResetButton.Content as string == text)
            return;
        zoomResetButton.Content = text;
        AutomationProperties.SetItemStatus(zoomResetButton, text);
    }

    /// <summary>Shows a page, counted from zero, and which way there are more.</summary>
    public void Update(int currentPage, int pageCount, Func<int, bool> navigate, bool totalIsEstimate = false)
    {
        string format = totalIsEstimate ? UiStrings.PageIndicatorPendingFormat : UiStrings.PageIndicatorFormat;
        string text = pageCount == 0
            ? UiStrings.PageIndicatorEmpty
            : UiStrings.Format(format, currentPage + 1, pageCount);
        // Room for the highest page number keeps the buttons in place while pages turn.
        pageIndicator.MinWidth = Math.Max(
            MinIndicatorWidth,
            UiStrings.Format(format, pageCount, pageCount).Length * IndicatorCharacterWidth);
        ArrangeZoom();
        pageIndicator.Update(text, currentPage, pageCount, totalIsEstimate, navigate);
        turnGroup.Visibility = pageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        previousButton.IsEnabled = pageCount > 1 && currentPage > 0;
        nextButton.IsEnabled = pageCount > 1 && currentPage < pageCount - 1;
    }
}
