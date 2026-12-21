using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace QuickLook.Next.App;

internal sealed class PreviewSearchBar(
    Border root, TextBox queryBox, TextBlock countText, Button previous, Button next)
{
    public Border Root => root;
    public bool IsOpen => root.Visibility == Visibility.Visible;
    public bool IsClearing { get; private set; }
    public string Query => queryBox.Text;

    public bool IsQueryBox(object? element) => ReferenceEquals(element, queryBox);

    public void Open()
    {
        root.Visibility = Visibility.Visible;
        queryBox.Focus(FocusState.Programmatic);
        queryBox.SelectAll();
    }

    public void Close()
    {
        root.Visibility = Visibility.Collapsed;
        IsClearing = true;
        try
        {
            queryBox.Text = "";
        }
        finally
        {
            IsClearing = false;
        }
    }

    public void ApplyMatches(int current, int count)
    {
        countText.Text = UiStrings.Format(UiStrings.TextSearchCountFormat, current, count);
        previous.IsEnabled = next.IsEnabled = count > 0;
    }
}
