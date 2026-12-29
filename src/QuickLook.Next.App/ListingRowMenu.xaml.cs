using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace QuickLook.Next.App;

/// <summary>What can be done with one row of a listing without opening it.</summary>
public sealed partial class ListingRowMenu : MenuFlyout
{
    private ListingRow? _row;

    public ListingRowMenu()
    {
        InitializeComponent();
        // Without it, the first button of the window would get the focus, and Space would press that.
        Closed += (_, _) => (Target as Control)?.Focus(FocusState.Programmatic);
    }

    internal event Action<ListingRow>? CopyRequested;
    internal event Action<ListingRow>? ExtractRequested;

    /// <param name="entry">The row is a file in an archive.</param>
    internal void ShowFor(ListingRow row, bool entry, FrameworkElement target, FlyoutShowOptions options)
    {
        _row = row;
        ExtractItem.Visibility = entry ? Visibility.Visible : Visibility.Collapsed;
        ShowAt(target, options);
    }

    private void OnCopyClick(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(_row!);
    private void OnExtractClick(object sender, RoutedEventArgs e) => ExtractRequested?.Invoke(_row!);
}
