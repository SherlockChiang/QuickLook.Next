using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace QuickLook.Next.App;

/// <summary>
/// The timeline and the buttons below a video or a sound. One bar serves both players, so it stays in
/// place when the next video takes over. <see cref="MediaControlsFader"/> decides when it is on screen.
/// </summary>
internal sealed partial class MediaTransportBar : UserControl
{
    // Below this the timeline would become too short, and two buttons move into the menu.
    private const double CompactWidth = 520;
    private const double MinVisibleMove = 0.5;
    // Local files are ready long before this, and should not make the bar flicker.
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(500);

    private readonly DispatcherQueueTimer _busyTimer;
    private MediaSlot? _slot;
    private readonly VideoHoverPreview _hover;
    private VideoFrameReader? _frames;
    private bool _isShown = true;
    private bool _isFullscreen;
    private bool _isUpdating;
    private bool _isPressed;
    private bool _isDragged;
    private bool _resumesAfterDrag;
    private bool _watchesFrames;

    public MediaTransportBar()
    {
        InitializeComponent();
        _hover = new VideoHoverPreview(HoverCard, HoverImage, HoverTime);
        Timeline.AddHandler(PointerMovedEvent, new PointerEventHandler(OnHover), handledEventsToo: true);
        Timeline.PointerExited += (_, _) => _hover.Hide();
        _busyTimer = DispatcherQueue.CreateTimer();
        _busyTimer.Interval = BusyDelay;
        _busyTimer.IsRepeating = false;
        _busyTimer.Tick += (_, _) => ShowBusy(_slot is { IsBusy: true });
        // The slider keeps these events to itself.
        Timeline.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => { _isPressed = true; _hover.Hide(); }), handledEventsToo: true);
        Timeline.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => EndDrag()), handledEventsToo: true);
        Timeline.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndDrag()), handledEventsToo: true);
        Timeline.ThumbToolTipValueConverter = new TimeConverter(this);
        Label(Timeline, "MediaPositionLabel", tip: false);
        Label(SpeedButton, "MediaSpeedLabel");
        Label(RepeatButton, "MediaRepeatLabel");
        Label(VolumeButton, "MediaVolumeLabel");
        Label(VolumeSlider, "MediaVolumeLabel", tip: false);
        Label(MuteButton, "MediaMuteLabel");
        Label(MoreButton, "MediaMoreLabel");
        ShowFullscreen(false);
    }

    private void OnHover(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Timeline);
        if (_isPressed || point.IsInContact || !_isShown || !Timeline.IsEnabled || _slot is not
            { ShowsPicture: true, Path: { } path, Facts: { } facts, IsBusy: false })
        {
            _hover.Hide();
            return;
        }
        var at = VideoFramePolicy.Position(point.Position.X, Timeline.ActualWidth, Duration);
        var size = VideoFramePolicy.Fit(facts.Width, facts.Height, VideoFramePolicy.ThumbnailWidth, VideoFramePolicy.ThumbnailHeight);
        if (size.Width > 0)
            _hover.Move(_frames ??= new(path), at, Duration, size, e.GetCurrentPoint(this).Position.X, ActualWidth);
    }

    public bool Engaged { get; private set; }

    // Hover, automatic playback and player callbacks deliberately never enter playback mode.
    public void Engage()
    {
        if (Engaged || _slot is null)
            return;
        Engaged = true;
        FollowPlayback();
    }

    public event Action? FullscreenRequested;
    public event Action<VideoFrameReader, TimeSpan, MediaFacts>? CopyRequested;

    public bool CopyFrame()
    {
        if (_slot is not { ShowsPicture: true, Path: { } path, Facts: { } facts } slot)
            return false;
        var position = slot.Position;
        _hover.Hide();
        CopyRequested?.Invoke(_frames ??= new(path), position, facts);
        return true;
    }

    private TimeSpan Duration => _slot?.Duration ?? TimeSpan.Zero;

    /// <summary>Turns to the file that is now shown.</summary>
    public void Follow(MediaSlot slot)
    {
        Leave();
        Engaged = false;
        _slot = slot;
        slot.PlaybackChanged += OnPlaybackChanged;
        slot.PositionChanged += OnPositionChanged;
        ApplyTheme();
        IsHitTestVisible = _isShown;
        Visibility = Visibility.Visible;
        Refresh();
    }

    /// <summary>Keeps the look for the moment that the last picture waits for the next one.</summary>
    public void Freeze()
    {
        Leave();
        IsHitTestVisible = false;
    }

    public void Close()
    {
        Leave();
        Visibility = Visibility.Collapsed;
        ApplyTheme();
    }

    /// <summary>Text draws in the colour of the window's new theme until the theme of the bar is set again.</summary>
    public void RefreshTheme()
    {
        RequestedTheme = ElementTheme.Default;
        ApplyTheme();
    }

    /// <summary>A picture can have any colour, so the bar on it stays dark in a light window too.</summary>
    private void ApplyTheme()
        => RequestedTheme = _slot is { ShowsPicture: true } ? ElementTheme.Dark : ElementTheme.Default;

    /// <summary>Fades the bar in or out.</summary>
    public void Show(bool show)
    {
        if (!show)
            _hover.Hide();
        _isShown = show;
        Surface.Opacity = show ? 1 : 0;
        IsHitTestVisible = show && _slot is not null;
        FollowPlayback();
    }

    public void ShowFullscreen(bool active)
    {
        _isFullscreen = active;
        FullscreenIcon.Glyph = active ? "\uE73F" : "\uE740";
        Label(FullscreenButton, active ? "ExitFullscreenLabel" : "FullscreenLabel");
    }

    /// <summary>Reads everything again, for example after a key changed it.</summary>
    public void Refresh()
    {
        if (_slot is not { } slot)
            return;
        TimeSpan duration = slot.Duration;
        _isUpdating = true;
        Timeline.IsEnabled = slot.CanSeek && duration > TimeSpan.Zero;
        Timeline.Maximum = Math.Max(duration.TotalSeconds, 0.01);
        _isUpdating = false;
        DurationText.Text = duration > TimeSpan.Zero ? MediaPlaybackPolicy.FormatTime(duration, duration) : "";
        SpeedButton.Content = FormatRate(slot.Rate);
        RepeatButton.IsChecked = slot.Player.IsLoopingEnabled;
        VolumeIcon.Glyph = MediaPlaybackPolicy.VolumeGlyph(slot.Player.Volume, slot.Player.IsMuted);
        FullscreenButton.Visibility = VisibleIf(slot.ShowsPicture);
        ShowPosition();
        FollowPlayback();
        ArrangeButtons();
    }

    private void Leave()
    {
        if (_slot is not { } slot)
            return;
        MoreMenu.Hide();
        MoreMenu.Items.Clear();
        _hover.Reset();
        _frames = null;
        slot.PlaybackChanged -= OnPlaybackChanged;
        slot.PositionChanged -= OnPositionChanged;
        _slot = null;
        _isPressed = _isDragged = _resumesAfterDrag = false;
        _busyTimer.Stop();
        ShowBusy(false);
        FollowPlayback();
    }

    private void OnPlaybackChanged(MediaSlot slot) => Refresh();

    private void OnPositionChanged(MediaSlot slot) => ShowPosition();

    /// <summary>The player reports its position four times a second, which is too coarse for a short clip.</summary>
    private void FollowPlayback()
    {
        bool plays = _slot is { IsPlaying: true };
        bool watch = plays && _isShown;
        if (watch != _watchesFrames)
        {
            _watchesFrames = watch;
            if (watch)
                CompositionTarget.Rendering += OnFrame;
            else
                CompositionTarget.Rendering -= OnFrame;
        }
        if (_slot is not { } slot)
            return;
        if (!slot.IsBusy)
        {
            _busyTimer.Stop();
            ShowBusy(false);
        }
        else if (!_busyTimer.IsRunning && BusyBar.Visibility == Visibility.Collapsed)
        {
            _busyTimer.Start();
        }
        // Dragging pauses in between, which is not what the button is about.
        bool showsPause = plays || slot.IsBusy || _resumesAfterDrag;
        PlayIcon.Glyph = showsPause ? "\uF8AE" : "\uF5B0";
        Label(PlayButton, Engaged
            ? (showsPause ? "MediaPauseLabel" : "MediaPlayLabel")
            : (showsPause ? "MediaInitialPause" : "MediaInitialPlay"));
    }

    private void OnFrame(object? sender, object e) => ShowPosition();

    private void ShowPosition()
    {
        if (_slot is not { } slot || _isPressed)
            return;
        double seconds = slot.Position.TotalSeconds;
        // Every new value lays the slider out again, and most frames would not move it by a pixel.
        double moved = Math.Abs(seconds - Timeline.Value) / Timeline.Maximum * Timeline.ActualWidth;
        if (moved >= MinVisibleMove || !slot.IsPlaying)
        {
            _isUpdating = true;
            Timeline.Value = seconds;
            _isUpdating = false;
        }
        ShowTime(seconds);
    }

    private void ShowTime(double seconds)
    {
        string text = MediaPlaybackPolicy.FormatTime(TimeSpan.FromSeconds(seconds), Duration);
        if (PositionText.Text != text)
            PositionText.Text = text;
    }

    private void ShowBusy(bool busy)
    {
        BusyBar.IsIndeterminate = busy;
        BusyBar.Visibility = VisibleIf(busy);
        Timeline.Opacity = busy ? 0 : 1;
        Timeline.IsHitTestVisible = !busy;
        if (busy)
            _hover.Hide();
    }

    private void OnTimelineChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdating || _slot is not { } slot)
            return;
        Engage();
        // The first change comes from the click itself. The next ones look for a moment, which works
        // better without bits of sound.
        if (_isPressed && !_isDragged)
        {
            _isDragged = true;
        }
        else if (_isPressed && slot.IsPlaying)
        {
            _resumesAfterDrag = true;
            slot.Player.Pause();
        }
        slot.SeekTo(TimeSpan.FromSeconds(e.NewValue));
        ShowTime(e.NewValue);
    }

    private void EndDrag()
    {
        bool resumes = _resumesAfterDrag;
        _isPressed = _isDragged = _resumesAfterDrag = false;
        if (_slot is not { } slot)
            return;
        // Someone who drags to the end does not ask for the beginning, which is what would play next.
        if (resumes && slot.Position < slot.Duration)
            slot.Player.Play();
        else
            Refresh();
    }

    private void OnPlayClick(object sender, RoutedEventArgs e)
    {
        Engage();
        _slot?.TogglePlayback();
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e)
    {
        Engage();
        FullscreenRequested?.Invoke();
    }

    private void OnRepeatClick(object sender, RoutedEventArgs e) => SetRepeats(RepeatButton.IsChecked == true);

    private void SetRepeats(bool repeats)
    {
        Engage();
        if (_slot is { } slot)
            slot.Player.IsLoopingEnabled = repeats;
        Refresh();
    }

    private void SetRate(double rate)
    {
        if (_slot is { } slot)
            slot.Rate = rate;
        Refresh();
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        if (_slot is { } slot)
            slot.Player.IsMuted = MuteButton.IsChecked == true;
        Refresh();
    }

    private void OnVolumeOpening(object sender, object e)
    {
        Engage();
        if (_slot is not { } slot)
            return;
        _isUpdating = true;
        VolumeSlider.Value = Math.Round(slot.Player.Volume * 100);
        MuteButton.IsChecked = slot.Player.IsMuted;
        _isUpdating = false;
        ShowVolume();
    }

    private void OnVolumeSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        ShowVolume();
        if (_isUpdating || _slot is not { } slot)
            return;
        slot.Player.Volume = MediaPlaybackPolicy.NormalizeVolume(e.NewValue / 100);
        // Whoever turns the volume up wants to hear something.
        slot.Player.IsMuted = false;
        MuteButton.IsChecked = false;
        Refresh();
    }

    private void ShowVolume() => VolumeText.Text = VolumeSlider.Value.ToString("0");

    private void OnSpeedMenuOpening(object sender, object e)
    {
        Engage();
        SpeedMenu.Items.Clear();
        AddRates(SpeedMenu.Items);
    }

    private void OnMoreMenuOpening(object sender, object e)
    {
        Engage();
        MoreMenu.Items.Clear();
        if (_slot is not { } slot)
            return;
        if (SpeedButton.Visibility == Visibility.Collapsed)
        {
            AddRates(AddSubmenu("MediaSpeedLabel").Items);
            AddSwitch("MediaRepeatLabel", slot.Player.IsLoopingEnabled, SetRepeats);
        }
        if (slot.ShowsPicture)
        {
            var copy = new MenuFlyoutItem
            {
                Text = UiStrings.Get("CopyVideoFrame"),
                KeyboardAcceleratorTextOverride = "Ctrl+C",
                Icon = new SymbolIcon(Symbol.Copy),
            };
            copy.Click += (_, _) => CopyFrame();
            MoreMenu.Items.Add(copy);
            AddSwitch(
                "MediaFillLabel",
                slot.Element.Stretch == Stretch.UniformToFill,
                fill => slot.Element.Stretch = fill ? Stretch.UniformToFill : Stretch.Uniform);
        }
        AddAudioTracks(slot);
        AddSubtitles(slot);
    }

    private void AddRates(IList<MenuFlyoutItemBase> items)
    {
        double current = _slot?.Rate ?? 1;
        foreach (double rate in MediaPlaybackPolicy.Rates)
            items.Add(Choice("speed", FormatRate(rate), Math.Abs(rate - current) < 0.01, () => SetRate(rate)));
    }

    private void AddAudioTracks(MediaSlot slot)
    {
        if (slot.AudioTracks is not { Count: > 1 } tracks)
            return;
        IList<MenuFlyoutItemBase> items = AddSubmenu("MediaAudioTrackLabel").Items;
        for (int index = 0; index < tracks.Count; index++)
        {
            int track = index;
            items.Add(Choice(
                "audio", TrackName(tracks[index].Label, tracks[index].Language, index),
                tracks.SelectedIndex == index, () => tracks.SelectedIndex = track));
        }
    }

    private void AddSubtitles(MediaSlot slot)
    {
        if (slot.Subtitles is not { Count: > 0 } subtitles)
            return;
        MediaPlaybackTimedMetadataTrackList tracks = slot.Item!.TimedMetadataTracks;
        IList<MenuFlyoutItemBase> items = AddSubmenu("MediaSubtitlesLabel").Items;
        bool IsOn(int index) => tracks.GetPresentationMode((uint)index) != TimedMetadataTrackPresentationMode.Disabled;
        void Select(int? chosen)
        {
            foreach (int index in subtitles)
                tracks.SetPresentationMode((uint)index, index == chosen
                    ? TimedMetadataTrackPresentationMode.PlatformPresented
                    : TimedMetadataTrackPresentationMode.Disabled);
        }
        items.Add(Choice("subtitles", UiStrings.Get("MediaSubtitlesOff"), !subtitles.Any(IsOn), () => Select(null)));
        foreach (int index in subtitles)
        {
            TimedMetadataTrack track = tracks[index];
            items.Add(Choice(
                "subtitles", TrackName(track.Label, track.Language, items.Count - 1), IsOn(index), () => Select(index)));
        }
    }

    private MenuFlyoutSubItem AddSubmenu(string label)
    {
        var submenu = new MenuFlyoutSubItem { Text = UiStrings.Get(label) };
        MoreMenu.Items.Add(submenu);
        return submenu;
    }

    private void AddSwitch(string label, bool isOn, Action<bool> change)
    {
        var item = new ToggleMenuFlyoutItem { Text = UiStrings.Get(label), IsChecked = isOn };
        item.Click += (_, _) => change(item.IsChecked);
        MoreMenu.Items.Add(item);
    }

    private static RadioMenuFlyoutItem Choice(string group, string text, bool isOn, Action choose)
    {
        var item = new RadioMenuFlyoutItem { GroupName = group, Text = text, IsChecked = isOn };
        item.Click += (_, _) => choose();
        return item;
    }

    private static string TrackName(string? label, string? language, int index)
        => MediaPlaybackPolicy.TrackName(label, language, index, UiStrings.Get("MediaTrackFormat"));

    private static string FormatRate(double rate) => rate.ToString("0.##") + "×";

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _hover?.Hide();
        ArrangeButtons();
    }

    private void ArrangeButtons()
    {
        bool compact = ActualWidth is > 0 and < CompactWidth;
        SpeedButton.Visibility = RepeatButton.Visibility = VisibleIf(!compact);
        MoreButton.Visibility = VisibleIf(
            compact || _slot is { ShowsPicture: true } or { AudioTracks.Count: > 1 } or { Subtitles.Count: > 0 });
    }

    // The digits of the position get as much room as those of the length, so that nothing moves.
    private void OnDurationSizeChanged(object sender, SizeChangedEventArgs e) => PositionText.MinWidth = e.NewSize.Width;

    private static Visibility VisibleIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private static void Label(FrameworkElement element, string key, bool tip = true)
    {
        string label = UiStrings.Get(key);
        if (AutomationProperties.GetName(element) == label)
            return;
        AutomationProperties.SetName(element, label);
        if (tip)
            ToolTipService.SetToolTip(element, label);
    }

    /// <summary>Shows the moment above the thumb while it is dragged.</summary>
    private sealed partial class TimeConverter(MediaTransportBar bar) : Microsoft.UI.Xaml.Data.IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language)
            => MediaPlaybackPolicy.FormatTime(TimeSpan.FromSeconds((double)value), bar.Duration);

        public object ConvertBack(object value, Type targetType, object parameter, string language)
            => throw new NotSupportedException();
    }
}
