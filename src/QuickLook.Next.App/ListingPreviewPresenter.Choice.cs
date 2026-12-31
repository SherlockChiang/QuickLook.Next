using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace QuickLook.Next.App;

/// <summary>
/// One click opens a row, so Ctrl and Shift choose as in Explorer. The rows chosen in this way leave together.
/// </summary>
internal sealed partial class ListingPreviewPresenter
{
    private string _listingSummary = "";
    private bool _choiceShown;
    private bool _changingChoice;

    private static bool Choosing
        => PreviewKeyboardRouter.IsVirtualKeyDown(VirtualKey.Control) || PreviewKeyboardRouter.IsVirtualKeyDown(VirtualKey.Shift);

    /// <summary>The chosen rows in the order of the list.</summary>
    public IReadOnlyList<ListingRow> Chosen => ChosenIn(Active);

    private string[] ChosenPaths => [.. Chosen.Select(row => row.Path)];

    /// <summary>The row that Enter opens. Of several it is the one with the focus.</summary>
    private ListingRow? Current
        => Chosen is { Count: > 1 } chosen && Active.XamlRoot is { } root
            && FocusManager.GetFocusedElement(root) is SelectorItem { Content: ListingRow focused } && chosen.Contains(focused)
            ? focused : Active.SelectedItem as ListingRow;

    public void ChooseOnly(ListingRow row) => Choose(Active, [row.Path]);

    public void SelectAll()
    {
        if (_hidden || Active.Items.Count == 0)
            return;
        Active.SelectRange(new ItemIndexRange(0, (uint)Active.Items.Count));
        if (!IsRow(FocusManager.GetFocusedElement(Active.XamlRoot)))
            FocusRows();
    }

    /// <summary>Keys that mean the chosen rows, wherever the focus is. Those of a text box belong to its text.</summary>
    public bool TryKeyOfChoice(VirtualKey key, bool controlDown, bool shiftDown, bool repeat)
    {
        if (!controlDown || shiftDown || PreviewKeyboardRouter.IsVirtualKeyDown(VirtualKey.Menu)
            || Shown is null || key is not (VirtualKey.A or VirtualKey.C or VirtualKey.S))
            return false;
        var chosen = Chosen;
        if (key != VirtualKey.A && chosen.Count == 0)
            return false;
        if (repeat)
            return true;
        if (key == VirtualKey.A)
            SelectAll();
        else if (key == VirtualKey.C)
            Transfer.Copy(chosen);
        else
            Transfer.Extract(chosen);
        return true;
    }

    /// <summary>Goes back to one row, from where the arrows go on.</summary>
    public bool TryEndChoice()
    {
        if (Chosen.Count < 2 || Current is not { } row)
            return false;
        ChooseOnly(row);
        return true;
    }

    public bool TryEscape() => Transfer.TryStop() || TryEndChoice();

    private bool IsOnlyChoice(ListingRow? row) => row is not null && ReferenceEquals(Active.SelectedItem, row) && Chosen.Count == 1;

    private static List<ListingRow> ChosenIn(ListViewBase view)
    {
        var chosen = new List<ListingRow>();
        if (view.ItemsSource is List<ListingRow> rows)
            foreach (var range in view.SelectedRanges.OrderBy(range => range.FirstIndex))
                for (int i = range.FirstIndex; i <= range.LastIndex && i < rows.Count; i++)
                    chosen.Add(rows[i]);
        return chosen;
    }

    private void Choose(ListViewBase view, IReadOnlyCollection<string> paths)
    {
        if (view.ItemsSource is not List<ListingRow> rows || rows.Count == 0)
            return;
        if (paths.Count < 2 && view.SelectedRanges.Sum(range => range.Length) < 2)
        {
            view.SelectedItem = paths.Count == 0 ? null : rows.FirstOrDefault(row => row.Path == paths.First());
            return;
        }
        var wanted = paths.ToHashSet(StringComparer.Ordinal);
        // The view tells of each step.
        _changingChoice = true;
        try
        {
            view.DeselectRange(new ItemIndexRange(0, (uint)rows.Count));
            for (int i = 0, start; i < rows.Count; i++)
            {
                for (start = i; i < rows.Count && wanted.Contains(rows[i].Path); i++) { }
                if (i > start)
                    view.SelectRange(new ItemIndexRange(start, (uint)(i - start)));
            }
        }
        finally { _changingChoice = false; }
        ShowChosen(view);
    }

    private void ShowSummary(string text)
    {
        _listingSummary = text;
        SetSummary(text);
    }

    private void SetSummary(string text)
    {
        _summary.Text = text;
        ToolTipService.SetToolTip(_summary, text);
    }

    private void ShowChosen(ListViewBase view)
    {
        if (_changingChoice || !ReferenceEquals(view, Active))
            return;
        var chosen = ChosenIn(view);
        bool many = chosen.Count > 1 && _currentListing is not null;
        if (many)
        {
            // Nobody knows how much is in a folder that was not opened.
            SetSummary(chosen.Any(row => row.IsFolder)
                ? UiStrings.Format(UiStrings.Get("ListingChosen"), chosen.Count)
                : UiStrings.Format(UiStrings.Get("ListingChosenSize"), chosen.Count,
                    PreviewMetadataFormatter.FormatBytes(chosen.Sum(row => Math.Max(0, row.Size)))));
        }
        else if (_choiceShown)
            SetSummary(_listingSummary);
        _choiceShown = many;
        _tools.ShowChoice(many, many ? ListingRowTransfer.Offers(_currentListing!, chosen) : default);
    }
}
