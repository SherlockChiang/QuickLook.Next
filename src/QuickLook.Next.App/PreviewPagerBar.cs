using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace QuickLook.Next.App;

/// <summary>The page bar above PDF, Word and PowerPoint previews. The open preview owns it.</summary>
internal sealed class PreviewPagerBar(Border bar, Button previousButton, Button nextButton, TextBlock pageIndicator)
{
    private const double MinIndicatorWidth = 62;
    private const double IndicatorCharacterWidth = 7;
    // The bar's left margin, border and padding, and both buttons with their spacing.
    private const double ChromeWidth = 132;

    /// <summary>Where the bar ends, from the left edge of the preview.</summary>
    public double Right => ChromeWidth + pageIndicator.MinWidth;

    /// <summary>Whether the open document has pages to turn.</summary>
    public bool IsVisible
    {
        get => bar.Visibility == Visibility.Visible;
        set => bar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Shows a page, counted from zero, and which way there are more.</summary>
    public void Update(int currentPage, int pageCount, bool totalIsEstimate = false)
    {
        string format = totalIsEstimate ? UiStrings.PageIndicatorPendingFormat : UiStrings.PageIndicatorFormat;
        string text = pageCount == 0
            ? UiStrings.PageIndicatorEmpty
            : UiStrings.Format(format, currentPage + 1, pageCount);
        // Room for the highest page number keeps the buttons in place while pages turn.
        pageIndicator.MinWidth = Math.Max(
            MinIndicatorWidth,
            UiStrings.Format(format, pageCount, pageCount).Length * IndicatorCharacterWidth);
        // Setting the same text again would announce it again.
        if (pageIndicator.Text != text)
            pageIndicator.Text = text;
        previousButton.IsEnabled = pageCount > 1 && currentPage > 0;
        nextButton.IsEnabled = pageCount > 1 && currentPage < pageCount - 1;
    }
}
