using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Core;
using Windows.ApplicationModel.DataTransfer;

namespace QuickLook.Next.App;

/// <summary>
/// Labelled values that can be copied: click anywhere on a row, select part of its value, or open its
/// menu. Rows are created only while the list is on screen.
/// </summary>
public sealed partial class PreviewDetailList : UserControl
{
    private const string CopyGlyph = "\uE8C8";
    private const string CopiedGlyph = "\uE73E";

    private readonly DetailRowTap _tap = new();
    private readonly DispatcherQueueTimer _copiedTimer;
    private IReadOnlyList<PreviewDetail> _details = [];
    private Grid? _menuRow;
    private Grid? _copiedRow;

    public PreviewDetailList()
    {
        InitializeComponent();
        _copiedTimer = DispatcherQueue.CreateTimer();
        _copiedTimer.Interval = TimeSpan.FromSeconds(1.5);
        _copiedTimer.IsRepeating = false;
        _copiedTimer.Tick += (_, _) => MarkCopied(null);
        // Text that can be selected keeps clicks to itself.
        Rows.AddHandler(TappedEvent, new TappedEventHandler(OnTapped), handledEventsToo: true);
    }

    /// <summary>Room for the labels. A card has wider ones than the rail beside an image.</summary>
    public double LabelWidth { get; set; } = 82;

    public double TextSize { get; set; } = 12;

    internal Action<string>? ShowStatus { get; set; }

    internal void Show(IReadOnlyList<PreviewDetail> details)
    {
        // The menu belongs to a row that is about to describe another file.
        RowMenu.Hide();
        _menuRow = null;
        _tap.Reset();
        MarkCopied(null);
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

    private static bool HasSelection(Grid row) => ValueOf(row).SelectedText.Length > 0;

    private static void SetHighlight(Grid row, bool on)
    {
        row.Children[0].Opacity = on ? 1 : 0;
        // A selection means the user is copying part of the value; do not cover its end.
        UIElement button = row.Children[^1];
        bool selecting = HasSelection(row);
        button.Opacity = on && !selecting ? 1 : 0;
        button.IsHitTestVisible = !selecting;
    }

    private void OnRowEntered(object sender, RoutedEventArgs e) => SetHighlight((Grid)sender, on: true);

    private void OnRowExited(object sender, RoutedEventArgs e) => SetHighlight((Grid)sender, on: false);

    private void OnRowPointerEntered(object sender, PointerRoutedEventArgs e) => OnPointerCrossed((Grid)sender, inside: true);

    private void OnRowPointerExited(object sender, PointerRoutedEventArgs e) => OnPointerCrossed((Grid)sender, inside: false);

    private void OnPointerCrossed(Grid row, bool inside)
    {
        _tap.OnPointerCrossed(row, HasSelection(row));
        SetHighlight(row, inside);
    }

    private void OnValueSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (((TextBlock)sender).Parent is not Grid row)
            return;
        _tap.OnSelectionChanged(row, HasSelection(row));
        SetHighlight(row, on: true);
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        // The button answers its own clicks.
        if (RowOf(e.OriginalSource) is { } row && _tap.Copies(row, HasSelection(row)))
            CopyValue(row);
    }

    /// <summary>The row that was clicked, or none for its button and the space between rows.</summary>
    private Grid? RowOf(object source)
    {
        var element = source as DependencyObject;
        while (element is not null and not ButtonBase)
        {
            DependencyObject? parent = VisualTreeHelper.GetParent(element);
            if (ReferenceEquals(parent, Rows))
                return element as Grid;
            element = parent;
        }
        return null;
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

    private void OnCopyRowButtonClick(object sender, RoutedEventArgs e) => CopyValue((Grid)((Button)sender).Parent);

    private void CopyValue(Grid row)
    {
        if (Copy(ValueOf(row).Text))
            MarkCopied(row);
    }

    /// <summary>The icon of a copied row is a check mark for a moment.</summary>
    private void MarkCopied(Grid? row)
    {
        _copiedTimer.Stop();
        if (_copiedRow is not null)
            IconOf(_copiedRow).Glyph = CopyGlyph;
        _copiedRow = row;
        if (row is null)
            return;
        IconOf(row).Glyph = CopiedGlyph;
        _copiedTimer.Start();
    }

    private static FontIcon IconOf(Grid row) => (FontIcon)((Button)row.Children[^1]).Content;

    private void OnCopyRowClick(object sender, RoutedEventArgs e)
    {
        if (_menuRow is null)
            return;
        TextBlock value = ValueOf(_menuRow);
        Copy(value.SelectedText is { Length: > 0 } selected ? selected : value.Text);
    }

    private void OnCopyAllClick(object sender, RoutedEventArgs e)
        => Copy(PreviewDetail.ToText(_details, UiStrings.Get("DetailLineFormat")));

    private bool Copy(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            ShowStatus?.Invoke(UiStrings.Get("DetailCopied"));
            return true;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "copy preview detail failed: " + ex.GetType().Name);
            return false;
        }
    }
}
