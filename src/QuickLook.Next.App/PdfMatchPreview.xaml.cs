using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace QuickLook.Next.App;

internal sealed partial class PdfMatchPreview : UserControl
{
    private PdfMatchExcerpt? _shown;

    public PdfMatchPreview() => InitializeComponent();

    public void Show(PdfMatchExcerpt? excerpt)
    {
        if (_shown == excerpt)
            return;
        _shown = excerpt;
        if (excerpt is not { } match)
        {
            Visibility = Visibility.Collapsed;
            Location.Text = Before.Text = Hit.Text = After.Text = "";
            return;
        }

        Location.Text = UiStrings.Format(UiStrings.Get("PdfMatchLocation"), match.PageIndex + 1, match.PageOccurrence);
        Before.Text = match.Before;
        Hit.Text = match.Match;
        After.Text = match.After;
        Visibility = Visibility.Visible;
    }
}
