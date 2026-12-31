using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace QuickLook.Next.App;

/// <summary>One card for a file whose content is not shown: what it is, a few facts, and the rest on request.</summary>
public sealed partial class FileCardView : UserControl
{
    private NativeRasterImage? _letters;

    public FileCardView()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => RefreshPalette();
    }

    internal event Action? OpenWithRequested;

    internal Action<string>? ShowStatus
    {
        set => Facts.ShowStatus = Technical.ShowStatus = value;
    }

    internal void Show(FileCard card)
    {
        Clear();
        NameText.Text = card.Name;
        SubtitleText.Text = card.Subtitle;
        Facts.Show(card.Facts);
        Technical.Show(card.Technical);
        Show(TechnicalPanel, card.Technical.Count > 0);
        Show(Programs, card.OffersPrograms);
        // Room for the letters, so that the facts hardly move when they arrive.
        Show(Letters, card.ShowsLetters);
        Letters.MinHeight = FileCardLayout.LettersHeight;
    }

    internal void ShowIcon(NativeRasterImage icon)
    {
        Icon.Source = PreviewHeroPresenter.CreateBitmapSource(icon);
        Show(PlainIcon, Icon.Source is null);
    }

    /// <summary>The letters of the font, or none when they could not be drawn.</summary>
    internal void ShowLetters(NativeRasterImage? letters)
    {
        _letters = letters;
        Letters.MinHeight = 0;
        Show(Letters, letters is not null);
        RefreshPalette();
    }

    internal void RefreshPalette()
    {
        if (_letters is not { } letters || NameText.Foreground is not SolidColorBrush { Color: var ink })
            return;
        LettersImage.Source = PreviewHeroPresenter.CreateBitmapSource(
            letters with { Bgra = FontSamplePixels.Colored(letters, (ink.A, ink.R, ink.G, ink.B)) });
    }

    internal void FocusContent() => Scroller.Focus(FocusState.Programmatic);

    internal void Clear()
    {
        _letters = null;
        Icon.Source = LettersImage.Source = null;
        Show(PlainIcon, true);
        NameText.Text = SubtitleText.Text = "";
        Facts.Show([]);
        Technical.Show([]);
        TechnicalPanel.IsExpanded = false;
        Scroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    private static void Show(UIElement element, bool show)
        => element.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

    private void OnOpenWithClick(object sender, RoutedEventArgs e) => OpenWithRequested?.Invoke();
}
