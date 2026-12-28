using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace QuickLook.Next.App;

internal sealed partial class PageJumpButton : UserControl
{
    private int _current;
    private int _count;
    private bool _estimated;
    private Func<int, bool>? _navigate;
    private bool _editing;

    public PageJumpButton()
    {
        InitializeComponent();
        AutomationProperties.SetName(Number, UiStrings.Get("PageJumpLabel"));
        ToolTipService.SetToolTip(Indicator, UiStrings.Get("PageJumpLabel"));
        Go.Content = UiStrings.Get("PageJumpGo");
        Unloaded += (_, _) => Reset();
    }

    public void Update(string label, int current, int count, bool estimated, Func<int, bool> navigate)
    {
        _current = current;
        _count = count;
        _estimated = estimated;
        _navigate = navigate;
        if (Label.Text != label)
        {
            Label.Text = label;
            AutomationProperties.SetName(Indicator, $"{UiStrings.Get("PageJumpLabel")} {label}");
        }
        if (count <= 1)
            Dismiss();
        else if (_editing)
            UpdateRange();
    }

    public bool TryOpen()
    {
        if (_count <= 1 || _navigate is null || !IsLoaded)
            return false;
        if (!_editing)
            Editor.ShowAt(Indicator);
        return true;
    }

    public bool Dismiss()
    {
        if (!_editing)
            return false;
        Editor.Hide();
        return true;
    }

    public void Reset()
    {
        _navigate = null;
        _count = 0;
        Dismiss();
    }

    private void OnOpening(object sender, object e)
    {
        _editing = true;
        Number.Text = (_current + 1).ToString(CultureInfo.InvariantCulture);
        UpdateRange();
    }

    private void OnOpened(object sender, object e)
    {
        Number.Focus(FocusState.Programmatic);
        Number.SelectAll();
    }

    private void OnClosed(object sender, object e) => _editing = false;

    private void UpdateRange()
    {
        // Word may finish computing its true page count while the user is typing.
        Range.Text = UiStrings.Format(UiStrings.Get(_estimated ? "PageJumpEstimatedRange" : "PageJumpRange"), _count);
        ValidateNumber();
    }

    private void OnNumberChanged(object sender, TextChangedEventArgs e) => ValidateNumber();

    private void ValidateNumber() => Go.IsEnabled = PageJumpPolicy.Target(Number.Text, _count).HasValue;

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Escape))
            return;
        e.Handled = true;
        if (e.Key == VirtualKey.Escape)
            Dismiss();
        else
            Submit();
    }

    private void OnGo(object sender, RoutedEventArgs e) => Submit();

    private void Submit()
    {
        if (_editing && PageJumpPolicy.Target(Number.Text, _count) is int target && _navigate?.Invoke(target) == true)
            Dismiss();
        else
            Number.SelectAll();
    }
}
