using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace QuickLook.Next.App;

internal enum PreviewInfoRailTab { Info, Exif, More }

internal sealed record InfoRailTabView(Button Button, FrameworkElement Underline, FrameworkElement Panel)
{
    public void SetSelected(bool selected)
    {
        Panel.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        Underline.Visibility = Panel.Visibility;
        Button.Opacity = selected ? 1.0 : 0.72;
        Button.BorderThickness = selected ? new Thickness(1) : new Thickness(0);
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

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (!enabled)
            _compactOpen = false;
        ApplyLayout();
        Select(PreviewInfoRailTab.Info);
    }

    public void Select(PreviewInfoRailTab tab)
    {
        info.SetSelected(tab == PreviewInfoRailTab.Info);
        exif.SetSelected(tab == PreviewInfoRailTab.Exif);
        more.SetSelected(tab == PreviewInfoRailTab.More);
        openLocation.Visibility = info.Panel.Visibility;
    }

    public void ToggleCompact()
    {
        if (!_enabled || !IsCompact(host.ActualWidth))
            return;
        _compactOpen = toggle.IsChecked == true;
        ApplyLayout();
        if (_compactOpen)
            info.Button.Focus(FocusState.Programmatic);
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
