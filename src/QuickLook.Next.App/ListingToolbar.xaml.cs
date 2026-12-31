using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace QuickLook.Next.App;

internal sealed partial class ListingToolbar : UserControl
{
    public event Action<int>? Navigate;
    public event Action<string?, bool?>? SortChanged;
    public event Action<bool>? ViewChanged;

    /// <summary>The sort menu closed, with or without a choice, and nobody went to its button with Tab.</summary>
    public event Action? SortMenuLeft;

    public event Action? ExtractRequested;
    public event Action? CopyRequested;
    public event Action? ClearRequested;

    public ListingToolbar()
    {
        InitializeComponent();
        FilterBox.PlaceholderText = UiStrings.ListingFilterPlaceholder;
        AutomationProperties.SetName(FilterBox, UiStrings.ListingFilterAccessibleName);
        Label(Details, UiStrings.Get("ListingDetails"));
        Label(Tiles, UiStrings.Get("ListingTiles"));
        ExtractText.Text = UiStrings.Get("ExtractRows");
        Label(ExtractChoice, UiStrings.Get("ExtractRowsHint"));
        Label(CopyChoice, UiStrings.Get("CopyRowsHint"));
        Label(ClearChoice, UiStrings.Get("ClearRowsHint"));
        ByName.Text = UiStrings.ListingSortName;
        ByModified.Text = UiStrings.ListingSortModified;
        ByType.Text = UiStrings.ListingSortType;
        BySize.Text = UiStrings.ListingSortSize;
        Ascending.Text = UiStrings.Get("ListingAscending");
        Descending.Text = UiStrings.Get("ListingDescending");
    }

    internal TextBox Filter => FilterBox;
    internal TextBlock Status => Summary;

    /// <summary>Whoever went to a button with Tab may want to press it again.</summary>
    internal bool HasTabFocus => Details.FocusState == FocusState.Keyboard || Tiles.FocusState == FocusState.Keyboard;

    private static void Label(FrameworkElement element, string text)
    {
        AutomationProperties.SetName(element, text);
        ToolTipService.SetToolTip(element, text);
    }

    public void ShowPath(string[] parts)
    {
        bool single = parts.Length == 1;
        Title.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        Trail.Visibility = single ? Visibility.Collapsed : Visibility.Visible;
        Title.Text = parts[^1];
        ToolTipService.SetToolTip(Title, parts[^1]);
        if (Trail.ItemsSource is not string[] current || !current.SequenceEqual(parts))
            Trail.ItemsSource = single ? null : parts;
        ToolTipService.SetToolTip(Trail, string.Join("  ›  ", parts));
    }

    public void UpdateSort(string column, bool ascending)
    {
        RadioMenuFlyoutItem field = column switch
        {
            "modified" => ByModified,
            "type" => ByType,
            "size" => BySize,
            _ => ByName,
        };
        field.IsChecked = true;
        var order = ascending ? Ascending : Descending;
        order.IsChecked = true;
        Label(Sort, UiStrings.Format(UiStrings.Get("ListingSortHint"), field.Text, order.Text));
    }

    public void UpdateView(bool grid)
    {
        Tiles.IsChecked = grid;
        Details.IsChecked = !grid;
    }

    /// <summary>Commands for several rows. They must not move the rows, which are being clicked.</summary>
    public void ShowChoice(bool many, (bool Extract, bool Copy) offers)
    {
        Choice.Visibility = many ? Visibility.Visible : Visibility.Collapsed;
        ExtractChoice.Visibility = offers.Extract ? Visibility.Visible : Visibility.Collapsed;
        CopyChoice.Visibility = offers.Copy ? Visibility.Visible : Visibility.Collapsed;
        MakeRoom();
    }

    // The filter keeps a usable width in a narrow window.
    private void MakeRoom()
        => Sort.Visibility = Views.Visibility
            = Choice.Visibility == Visibility.Visible && ActualWidth < 360 ? Visibility.Collapsed : Visibility.Visible;

    private void OnExtract(object sender, RoutedEventArgs args) => ExtractRequested?.Invoke();
    private void OnCopy(object sender, RoutedEventArgs args) => CopyRequested?.Invoke();
    private void OnClear(object sender, RoutedEventArgs args) => ClearRequested?.Invoke();

    private void OnNavigate(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
        => Navigate?.Invoke(args.Index);

    private void ChooseSort(object sender, RoutedEventArgs args)
        => SortChanged?.Invoke((string)((RadioMenuFlyoutItem)sender).Tag, null);

    private void ChooseOrder(object sender, RoutedEventArgs args)
        => SortChanged?.Invoke(null, ReferenceEquals(sender, Ascending));

    // The menu gives the focus back to its button, which happens after this event.
    private void OnSortMenuClosed(object sender, object args)
        => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (Sort.FocusState != FocusState.Keyboard)
                SortMenuLeft?.Invoke();
        });

    private void OnView(object sender, RoutedEventArgs args)
    {
        bool grid = ReferenceEquals(sender, Tiles);
        UpdateView(grid);
        ViewChanged?.Invoke(grid);
    }

    private void OnResize(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 610;
        Grid.SetColumnSpan(Location, compact ? 2 : 1);
        Grid.SetRow(Commands, compact ? 1 : 0);
        Grid.SetColumn(Commands, compact ? 0 : 1);
        Grid.SetColumnSpan(Commands, compact ? 2 : 1);
        FilterColumn.Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(200);
        ExtractText.Visibility = e.NewSize.Width >= 760 ? Visibility.Visible : Visibility.Collapsed;
        Commands.Margin = new Thickness(0, compact ? 8 : 0, 0, 0);
        MakeRoom();
    }
}
