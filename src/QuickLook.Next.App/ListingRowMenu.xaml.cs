using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace QuickLook.Next.App;

/// <summary>What can be done with rows of a listing without opening them.</summary>
public sealed partial class ListingRowMenu : MenuFlyout
{
    private readonly string _copyFile;
    private IReadOnlyList<ListingRow> _rows = [];

    public ListingRowMenu()
    {
        InitializeComponent();
        _copyFile = CopyItem.Text;
        SelectAllItem.Text = UiStrings.Get("SelectAllRows");
        // Without it, the first button of the window would get the focus, and Space would press that.
        Closed += (_, _) => (Target as Control)?.Focus(FocusState.Programmatic);
    }

    internal event Action<IReadOnlyList<ListingRow>>? CopyRequested;
    internal event Action<IReadOnlyList<ListingRow>>? ExtractRequested;
    internal event Action? SelectAllRequested;

    /// <param name="extract">The rows are files or folders in an archive.</param>
    internal void ShowFor(IReadOnlyList<ListingRow> rows, bool extract, FrameworkElement target, FlyoutShowOptions options)
    {
        _rows = rows;
        ExtractItem.Visibility = extract ? Visibility.Visible : Visibility.Collapsed;
        CopyItem.Text = rows is [{ IsFolder: false }] ? _copyFile : UiStrings.Get("CopyRows");
        ShowAt(target, options);
    }

    private void OnCopyClick(object sender, RoutedEventArgs e) => CopyRequested?.Invoke(_rows);
    private void OnExtractClick(object sender, RoutedEventArgs e) => ExtractRequested?.Invoke(_rows);
    private void OnSelectAllClick(object sender, RoutedEventArgs e) => SelectAllRequested?.Invoke();
}
