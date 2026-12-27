using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace QuickLook.Next.App;

/// <summary>
/// The player's own buttons, and one for full screen, which it does not offer on the desktop.
/// <see cref="MediaControlsFader"/> decides when they are on screen.
/// </summary>
public sealed partial class VideoTransportControls : MediaTransportControls
{
    internal const string BarName = "ControlPanel_ControlPanelVisibilityStates_Border";

    private FrameworkElement? _bar;
    private AppBarButton? _fullscreenButton;
    private AppBarToggleButton? _repeatButton;
    private bool _showsBar = true;
    private bool _repeats;
    private bool _canShowFullscreen;
    private bool _isFullscreen;

    internal event Action? FullscreenRequested;

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _repeatButton = GetTemplateChild("RepeatButton") as AppBarToggleButton;
        if (GetTemplateChild("MediaControlsCommandBar") is CommandBar bar)
        {
            _fullscreenButton = new AppBarButton
            {
                LabelPosition = CommandBarLabelPosition.Collapsed,
                Style = (GetTemplateChild("ZoomButton") as AppBarButton)?.Style,
            };
            _fullscreenButton.Click += (_, _) => FullscreenRequested?.Invoke();
            bar.PrimaryCommands.Add(_fullscreenButton);
        }
        TakeOverBar();
        ShowBar(_showsBar);
        ShowRepeats(_repeats);
        UpdateFullscreenButton();
    }

    /// <summary>Fades the timeline and the buttons in or out.</summary>
    internal void ShowBar(bool show)
    {
        _showsBar = show;
        if (show)
            Show();
        else
            Hide();
        if (_bar is null)
            return;
        _bar.Opacity = show ? 1 : 0;
        _bar.IsHitTestVisible = show;
    }

    /// <summary>
    /// The player only moves the timeline along while it believes that it is visible, and it stops to
    /// believe so by itself, for example when playback goes on after a pause.
    /// </summary>
    internal void KeepTimelineMoving() => Show();

    /// <summary>
    /// The player also fades the bar on its own, for every file that it opens and with every pause.
    /// </summary>
    private void TakeOverBar()
    {
        _bar = GetTemplateChild(BarName) as FrameworkElement;
        if (_bar is null || VisualTreeHelper.GetChild(this, 0) is not FrameworkElement root)
            return;
        foreach (VisualStateGroup group in VisualStateManager.GetVisualStateGroups(root))
        {
            if (group.Name != "ControlPanelVisibilityStates")
                continue;
            foreach (VisualState state in group.States)
                state.Storyboard = null;
        }
        _bar.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(250) };
    }

    /// <summary>The button follows the player only when it was clicked itself.</summary>
    internal void ShowRepeats(bool repeats)
    {
        _repeats = repeats;
        if (_repeatButton is not null)
            _repeatButton.IsChecked = repeats;
    }

    internal void ShowFullscreen(bool available, bool active)
    {
        _canShowFullscreen = available;
        _isFullscreen = active;
        UpdateFullscreenButton();
    }

    private void UpdateFullscreenButton()
    {
        if (_fullscreenButton is null)
            return;
        string label = UiStrings.Get(_isFullscreen ? "ExitFullscreenLabel" : "FullscreenLabel");
        _fullscreenButton.Icon = new FontIcon { Glyph = _isFullscreen ? "\uE73F" : "\uE740" };
        _fullscreenButton.Label = label;
        _fullscreenButton.Visibility = _canShowFullscreen
            ? Visibility.Visible
            : Visibility.Collapsed;
        AutomationProperties.SetName(_fullscreenButton, label);
        ToolTipService.SetToolTip(_fullscreenButton, label);
    }
}
