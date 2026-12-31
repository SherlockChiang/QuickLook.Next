using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using QuickLook.Next.Core;
using Windows.ApplicationModel.DataTransfer;

namespace QuickLook.Next.App;

/// <summary>
/// Labelled values that can be copied: select part of one, use the button of the row under the
/// pointer, or open its menu. Rows are created only while the list is on screen.
/// </summary>
public sealed partial class PreviewDetailList : UserControl
{
    private IReadOnlyList<PreviewDetail> _details = [];
    private Grid? _menuRow;

    public PreviewDetailList() => InitializeComponent();

    /// <summary>Room for the labels. A card has wider ones than the rail beside an image.</summary>
    public double LabelWidth { get; set; } = 82;

    public double TextSize { get; set; } = 12;

    internal Action<string>? ShowStatus { get; set; }

    internal void Show(IReadOnlyList<PreviewDetail> details)
    {
        // The menu belongs to a row that is about to describe another file.
        RowMenu.Hide();
        _menuRow = null;
        Rows.ItemsSource = _details = details;
    }

    internal static string CopyName(string label) => UiStrings.Format(UiStrings.Get("CopyDetailFormat"), label);

    // Rows are reused, but only within a list, where they all look the same.
    private void OnRowPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs e)
    {
        var row = (Grid)e.Element;
        row.ColumnDefinitions[0].Width = new GridLength(LabelWidth);
        ((TextBlock)row.Children[1]).FontSize = ValueOf(row).FontSize = TextSize;
    }

    private static TextBlock ValueOf(Grid row) => (TextBlock)row.Children[2];

    private static void SetHighlight(Grid row, bool on)
    {
        row.Children[0].Opacity = on ? 1 : 0;
        // A selection means the user is copying part of the value; do not cover its end.
        UIElement button = row.Children[^1];
        bool selecting = ValueOf(row).SelectedText.Length > 0;
        button.Opacity = on && !selecting ? 1 : 0;
        button.IsHitTestVisible = !selecting;
    }

    private void OnRowEntered(object sender, RoutedEventArgs e) => SetHighlight((Grid)sender, on: true);

    private void OnRowExited(object sender, RoutedEventArgs e) => SetHighlight((Grid)sender, on: false);

    private void OnValueSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (((TextBlock)sender).Parent is Grid row)
            SetHighlight(row, on: true);
    }

    private void OnRowContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        _menuRow = (Grid)sender;
        // Marks the row, and gives the focus somewhere to return to other than the first button.
        ValueOf(_menuRow).Focus(FocusState.Pointer);
        RowMenu.ShowAt(sender, e.TryGetPosition(sender, out Windows.Foundation.Point position)
            ? new FlyoutShowOptions { Position = position }
            : new FlyoutShowOptions());
    }

    private void OnCopyRowButtonClick(object sender, RoutedEventArgs e) => Copy(ValueOf((Grid)((Button)sender).Parent).Text);

    private void OnCopyRowClick(object sender, RoutedEventArgs e)
    {
        if (_menuRow is null)
            return;
        TextBlock value = ValueOf(_menuRow);
        Copy(value.SelectedText is { Length: > 0 } selected ? selected : value.Text);
    }

    private void OnCopyAllClick(object sender, RoutedEventArgs e)
        => Copy(PreviewDetail.ToText(_details, UiStrings.Get("DetailLineFormat")));

    private void Copy(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            ShowStatus?.Invoke(UiStrings.Get("DetailCopied"));
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "copy preview detail failed: " + ex.GetType().Name);
        }
    }
}
