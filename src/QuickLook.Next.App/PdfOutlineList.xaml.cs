using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using QuickLook.Next.Core;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>The table of contents of a PDF.</summary>
internal sealed partial class PdfOutlineList : UserControl
{
    // Adding more rows than this one by one takes longer than making the list anew.
    private const int ManyRows = 300;
    private PdfOutlineTree? _tree;
    private ObservableCollection<PdfOutlineRow> _rows = [];

    public PdfOutlineList()
    {
        InitializeComponent();
        Heading.Text = UiStrings.Get("PdfOutline");
        AutomationProperties.SetName(Titles, Heading.Text);
        string close = UiStrings.Get("PdfOutlineClose");
        AutomationProperties.SetName(CloseButton, close);
        ToolTipService.SetToolTip(CloseButton, close + " (O)");
    }

    /// <summary>A title was chosen, given by its position in the table of contents.</summary>
    public event Action<int>? Chosen;
    public event Action? CloseRequested;

    /// <param name="limit">Titles that are there when the document has more, otherwise null.</param>
    public void Show(PdfOutlineTree? tree, int? limit)
    {
        _tree = tree;
        MakeRows();
        Limit.Visibility = limit is null ? Visibility.Collapsed : Visibility.Visible;
        Limit.Text = limit is { } count ? UiStrings.Format(UiStrings.Get("PdfOutlineLimitFormat"), count) : "";
    }

    /// <summary>Marks the row of the part that is read.</summary>
    public void Select(int row)
    {
        if (row >= _rows.Count || Titles.SelectedIndex == row)
            return;
        Titles.SelectedIndex = row;
        if (row >= 0)
            Titles.ScrollIntoView(_rows[row]);
    }

    public void Toggle(int item)
    {
        if (_tree is null)
            return;
        (int first, int count) = _tree.Toggle(item);
        if (count == 0)
            return;
        int? marked = (Titles.SelectedItem as PdfOutlineRow)?.Item;
        _rows[first - 1].IsOpen = _tree.IsOpen(item);
        if (Math.Abs(count) > ManyRows)
        {
            MakeRows();
            Titles.UpdateLayout();
            Titles.ScrollIntoView(_rows[first - 1]);
        }
        else
        {
            for (int index = 0; index < count; index++)
                _rows.Insert(first + index, MakeRow(_tree.Rows[first + index]));
            for (int index = count; index < 0; index++)
                _rows.RemoveAt(first);
        }
        // The marked row may be gone.
        if (marked is { } title && Titles.SelectedItem is null)
            Titles.SelectedIndex = _tree.RowOf(title);
    }

    private void MakeRows()
    {
        _rows = _tree is null ? [] : [.. _tree.Rows.Select(MakeRow)];
        Titles.ItemsSource = _rows;
    }

    private PdfOutlineRow MakeRow(int item)
        => new(item, _tree![item], _tree.HasChildren(item)) { IsOpen = _tree.IsOpen(item) };

    private void OnTitleClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not PdfOutlineRow row)
            return;
        Titles.SelectedItem = row;
        Chosen?.Invoke(row.Item);
    }

    private void OnToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PdfOutlineRow row })
            Toggle(row.Item);
    }

    // The window would turn pages with these keys.
    private void OnTitlesPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Left or VirtualKey.Right)
            || Titles.ItemFromContainer(e.OriginalSource as DependencyObject) is not PdfOutlineRow row)
        {
            return;
        }
        e.Handled = true;
        if (!row.HasChildren || row.IsOpen == (e.Key == VirtualKey.Right))
            return;
        Toggle(row.Item);
        // A list that was made anew has lost the focus.
        (Titles.ContainerFromIndex(_tree!.RowOf(row.Item)) as Control)?.Focus(FocusState.Keyboard);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
