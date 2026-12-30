using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace QuickLook.Next.App;

/// <summary>The header and the virtualized rows share the same breakpoints. The name takes all spare space.</summary>
public sealed class ListingColumns : Grid
{
    public ListingColumns()
    {
        ColumnDefinitions.Add(new() { Width = new GridLength(30) });
        ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new() { Width = new GridLength(168) });
        ColumnDefinitions.Add(new() { Width = new GridLength(124) });
        ColumnDefinitions.Add(new() { Width = new GridLength(94) });
        SizeChanged += (_, args) =>
        {
            ShowColumn(2, args.NewSize.Width >= 530, 168);
            ShowColumn(3, args.NewSize.Width >= 690, 124);
        };
    }

    private void ShowColumn(int column, bool visible, int width)
    {
        var definition = ColumnDefinitions[column];
        if ((definition.Width.Value > 0) == visible)
            return;
        definition.Width = new GridLength(visible ? width : 0);
        foreach (var child in Children.OfType<FrameworkElement>())
            if (GetColumn(child) == column)
                child.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }
}
