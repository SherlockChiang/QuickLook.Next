using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace QuickLook.Next.App;

/// <summary>The pages of a PDF as small pictures.</summary>
internal sealed partial class PdfPageList : UserControl
{
    private PdfPageRow[] _rows = [];
    // Tells the page that is read from one that the reader chose here.
    private int _marked = -1;

    public PdfPageList()
    {
        InitializeComponent();
        Heading.Text = UiStrings.Get("PdfPages");
        AutomationProperties.SetName(Pages, Heading.Text);
        string close = UiStrings.Get("PdfPagesClose");
        AutomationProperties.SetName(CloseButton, close);
        ToolTipService.SetToolTip(CloseButton, close + " (P)");
    }

    /// <summary>A page was chosen with the mouse or the arrow keys.</summary>
    public event Action<int>? Chosen;
    public event Action? CloseRequested;

    /// <summary>A page got a place in the list, or lost it.</summary>
    public event Action<int, bool>? Placed;

    /// <summary>The first and the last page in view.</summary>
    public (int First, int Last) View
        => Pages.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: >= 0 } panel
            ? (panel.FirstVisibleIndex, panel.LastVisibleIndex) : (0, 0);

    public void Show(PdfPageRow[] rows)
    {
        _rows = rows;
        _marked = -1;
        Pages.ItemsSource = rows;
    }

    /// <summary>Marks the page that is read.</summary>
    public void Select(int page)
    {
        if (page >= _rows.Length)
            return;
        _marked = page;
        if (Pages.SelectedIndex == page)
            return;
        Pages.SelectedIndex = page;
        Pages.ScrollIntoView(_rows[page]);
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int page = Pages.SelectedIndex;
        if (page < 0 || page == _marked)
            return;
        _marked = page;
        Chosen?.Invoke(page);
    }

    // The marked page may have been scrolled out of the middle of the view.
    private void OnPageClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PdfPageRow row && row.Index == Pages.SelectedIndex)
            Chosen?.Invoke(row.Index);
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        // A place in the list of the previous document may be taken back late.
        if (args.Item is PdfPageRow row && row.Index < _rows.Length && ReferenceEquals(_rows[row.Index], row))
            Placed?.Invoke(row.Index, !args.InRecycleQueue);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
