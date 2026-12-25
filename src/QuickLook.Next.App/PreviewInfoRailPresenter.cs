using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace QuickLook.Next.App;

internal enum PreviewInfoRailTab { Info, Exif, More }

internal sealed record InfoRailTabView(ToggleButton Button, FrameworkElement Panel)
{
    public void SetSelected(bool selected)
    {
        Panel.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        // Also restores the state of the open tab, which a click on it has just switched off.
        Button.IsChecked = selected;
    }
}

internal sealed class PreviewInfoRailPresenter(
    PreviewPanelController panels,
    FrameworkElement host,
    ToggleButton toggle,
    FrameworkElement openLocation,
    InfoRailTabView info,
    InfoRailTabView exif,
    InfoRailTabView more)
{
    private const double CompactWidth = 720;
    private bool _enabled;
    private bool _compactOpen;
    private InfoRailTabView? _selected;

    /// <summary>The open tab stays, so that the same details of several images can be compared.</summary>
    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        ApplyLayout();
    }

    /// <summary>Closing the preview ends the comparison, so the next one starts with the file information.</summary>
    public void Reset()
    {
        _compactOpen = false;
        Select(PreviewInfoRailTab.Info);
    }

    public void Select(PreviewInfoRailTab tab)
    {
        _selected = tab switch
        {
            PreviewInfoRailTab.Exif => exif,
            PreviewInfoRailTab.More => more,
            _ => info,
        };
        foreach (InfoRailTabView view in (ReadOnlySpan<InfoRailTabView>)[info, exif, more])
            view.SetSelected(view == _selected);
        openLocation.Visibility = info.Panel.Visibility;
    }

    public void ToggleCompact()
    {
        if (!_enabled || !IsCompact(host.ActualWidth))
            return;
        _compactOpen = toggle.IsChecked == true;
        ApplyLayout();
        if (_compactOpen)
            (_selected ?? info).Button.Focus(FocusState.Programmatic);
    }

    public void OnSizeChanged(SizeChangedEventArgs e)
    {
        if (_enabled && IsCompact(e.PreviousSize.Width) != IsCompact(e.NewSize.Width))
            ApplyLayout();
    }

    public void ApplyLayout()
    {
        bool compact = IsCompact(host.ActualWidth);
        if (!compact)
            _compactOpen = false;
        panels.ApplyRasterLayout(_enabled, compact, _compactOpen);
        toggle.Visibility = _enabled && compact ? Visibility.Visible : Visibility.Collapsed;
        toggle.IsChecked = _compactOpen;
        string action = _compactOpen ? UiStrings.HidePreviewDetails : UiStrings.ShowPreviewDetails;
        AutomationProperties.SetName(toggle, action);
        ToolTipService.SetToolTip(toggle, action);
    }

    private static bool IsCompact(double width) => width is > 0 and < CompactWidth;
}
