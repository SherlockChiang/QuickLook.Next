using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed record ImageCompareView(
    Grid Panes, ImageComparePane Pane, FrameworkElement CaptionRow, TextBlock Caption,
    FrameworkElement Toolbar, ToggleButton Button);

/// <summary>
/// Two images side by side. The preview stays on the left, and every command still works on it. The
/// arrow keys and the film strip choose the image on the right. Zooming, moving or turning one does
/// the same to the other; with Ctrl held, the mouse moves only the image under it.
/// </summary>
internal sealed class ImageCompareController
{
    // In a narrower window the zoom presets need the room; the key and the menu still work there.
    private const double MinToolbarWidth = 512;

    private readonly PreviewCoordinator _coordinator;
    private readonly RasterPreviewPresenter _left;
    private readonly RasterPreviewPresenter _right;
    private readonly ImageCompareView _view;
    private readonly ShellNavigationController _navigation;
    private readonly IFilmstripNavigation _filmstrip;
    private readonly PreviewWindowLayout _layout;
    private readonly PreviewInfoRailPresenter _rail;
    private readonly Action<string> _showStatus;
    private readonly Action<FrameworkElement, string, AutomationNotificationKind, AutomationNotificationProcessing> _announce;
    private readonly ImageViewLink _link;
    private string? _other;
    private bool _looking;
    private bool _animated;

    public ImageCompareController(
        PreviewCoordinator coordinator, RasterPreviewPresenter left, ImageCompareView view,
        ShellNavigationController navigation, IFilmstripNavigation filmstrip,
        PreviewWindowLayout layout, PreviewInfoRailPresenter rail, Action<string> showStatus,
        Action<FrameworkElement, string, AutomationNotificationKind, AutomationNotificationProcessing> announce)
    {
        (_coordinator, _left, _right, _view) = (coordinator, left, view.Pane.Image, view);
        (_navigation, _filmstrip, _layout, _rail) = (navigation, filmstrip, layout, rail);
        (_showStatus, _announce) = (showStatus, announce);
        _link = new ImageViewLink(_left.View, _right.View);
        _left.Moved += alone => OnMoved(leftMoved: true, alone);
        _right.Moved += alone => OnMoved(leftMoved: false, alone);
        view.Toolbar.SizeChanged += (_, _) => UpdateButton();
        view.Pane.ImageShown += OnImageShown;
        view.Pane.ShowOnlyRequested += () => _ = _other is { } path ? _navigation.SelectImageAsync(path) : Task.CompletedTask;
    }

    private PreviewSession Session => _coordinator.Session;

    public bool IsActive { get; private set; }

    /// <summary>The image on the right, or null without a comparison.</summary>
    public string? OtherPath => _other;

    /// <summary>An image that plays is drawn by another presenter and has no still picture to compare.</summary>
    public bool IsAvailable => _left.HasSurface && _navigation.CanNavigate;

    public static string CaptionFor(string? path, RasterPreviewPresenter image, FileProbe? probe)
    {
        var parts = new List<string> { Path.GetFileName(path) ?? "" };
        var (width, height) = image.SourceSize;
        if (width > 0 && height > 0)
            parts.Add(UiStrings.Format(UiStrings.Get("ImageMetadataDimensionsFormat"), width, height));
        if (probe is not null)
            parts.Add(PreviewMetadataFormatter.FormatBytes(probe.Size));
        return string.Join("  |  ", parts);
    }

    /// <summary>Puts a chosen image beside the shown one. That one has just been opened for it, or was shown before.</summary>
    public void CompareWith(string left, string right)
    {
        if (!string.Equals(Session.ActivePath, left, StringComparison.OrdinalIgnoreCase)
            || !Session.Selection.Contains(right, StringComparer.OrdinalIgnoreCase))
            return;
        if (!IsAvailable || _animated)
            _showStatus(UiStrings.Get("CompareStillOnly"));
        else if (IsActive)
            Show(right);
        else
            Begin(right);
    }

    public Task ToggleAsync()
    {
        if (IsActive)
        {
            End();
            return Task.CompletedTask;
        }
        // A click has already changed the look of the button, and there may be nothing to compare.
        _view.Button.IsChecked = false;
        return LookAsync(async session =>
        {
            string[] selection = Session.Selection;
            string? other = await _navigation.FindOtherImageAsync(session.Path, 1, session.Token)
                ?? await _navigation.FindOtherImageAsync(session.Path, -1, session.Token);
            if (!Session.IsCurrentContent(session) || !IsAvailable || !ReferenceEquals(selection, Session.Selection))
                return;
            if (other is null)
                _showStatus(UiStrings.Get("CompareNoImage"));
            else
                Begin(other);
        });
    }

    /// <summary>The arrow keys choose the image on the right, or without one the next preview.</summary>
    public Task BrowseAsync(int delta, bool imagesOnly)
    {
        if (!IsActive)
            return _navigation.NavigateAsync(delta, imagesOnly);
        if (_other is not { } from)
            return Task.CompletedTask;
        return LookAsync(async session =>
        {
            string[] selection = Session.Selection;
            string? next = await _navigation.FindOtherImageAsync(from, delta, session.Token);
            if (next is not null && IsActive && _other == from && Session.IsCurrentContent(session)
                && ReferenceEquals(selection, Session.Selection))
                Show(next);
        });
    }

    public void FollowSelection()
    {
        if (!IsActive)
            return;
        string? next = _navigation.ComparisonAfterSelectionChange(_other);
        if (next is null)
            End();
        else if (!string.Equals(next, _other, StringComparison.OrdinalIgnoreCase))
            Show(next);
    }

    public Task SelectAsync(string path)
    {
        if (!IsActive)
            return _navigation.SelectImageAsync(path);
        if (Session.IsCurrentPath(path))
            _filmstrip.SelectCurrent(_other!);
        else if (!string.Equals(path, _other, StringComparison.OrdinalIgnoreCase))
            Show(path);
        return Task.CompletedTask;
    }

    /// <summary>Escape leaves the comparison first, and the preview only after that.</summary>
    public bool TryEnd()
    {
        if (!IsActive)
            return false;
        End();
        return true;
    }

    public void End(bool restoreWindow = true)
    {
        if (!IsActive)
            return;
        IsActive = false;
        _other = null;
        _view.Pane.Close();
        ApplyLayout();
        _layout.EndWidening(restoreWindow);
        if (Session.CurrentPath is { } path)
            _filmstrip.SelectCurrent(path);
    }

    /// <summary>The button belongs to still images. Playback can begin a moment after the first frame is shown.</summary>
    public void FollowPlayback(bool animated)
    {
        if (animated && IsActive)
        {
            End();
            _showStatus(UiStrings.Get("CompareStillOnly"));
        }
        _animated = animated;
        UpdateButton();
    }

    private void UpdateButton()
        => _view.Button.Visibility = _animated || _view.Toolbar.ActualWidth is > 0 and < MinToolbarWidth
            ? Visibility.Collapsed
            : Visibility.Visible;

    private async Task LookAsync(Func<PreviewSessionSnapshot, Task> look)
    {
        if (_looking || !IsAvailable || !Session.TryBeginFileAction(out PreviewSessionSnapshot session))
            return;
        _looking = true;
        try
        {
            await look(session);
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "looking for an image to compare failed: " + ex.Message);
        }
        finally
        {
            _looking = false;
        }
    }

    private void Begin(string other)
    {
        IsActive = true;
        _view.Caption.Text = CaptionFor(Session.CurrentPath, _left, _coordinator.CurrentProbe);
        ApplyLayout();
        Widen(_left);
        Show(other);
    }

    private void Show(string path)
    {
        _other = path;
        _filmstrip.SelectCurrent(path);
        _ = _view.Pane.OpenAsync(path);
    }

    private void OnImageShown()
    {
        if (!IsActive)
            return;
        _link.Reset();
        Follow(leftMoved: true);
        Widen(_right);
        _announce(
            _view.Pane, UiStrings.Format(UiStrings.Get("CompareShownFormat"), Path.GetFileName(_other) ?? ""),
            AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent);
    }

    private void OnMoved(bool leftMoved, bool alone)
    {
        if (!IsActive)
            return;
        if (alone)
        {
            _link.Adjust();
            ShowZoom();
        }
        else
        {
            Follow(leftMoved);
        }
    }

    private void Follow(bool leftMoved)
    {
        (leftMoved ? _right : _left).Follow(() => _link.Follow(leftMoved));
        ShowZoom();
    }

    private void ShowZoom()
        => _view.Pane.ShowZoom(!_right.View.IsFit && Math.Abs(_right.View.Scale / _left.View.Scale - 1) > 0.005);

    private void Widen(RasterPreviewPresenter other)
        => _layout.Widen(PreviewWindowBounds.FitPair(
            (_left.View.ShownWidth, _left.View.ShownHeight), (other.View.ShownWidth, other.View.ShownHeight),
            _layout.GetMaxContentSize(PreviewWindowBounds.Comparison)));

    private void ApplyLayout()
    {
        _view.Panes.ColumnDefinitions[1].Width = IsActive ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        _view.Panes.ColumnSpacing = IsActive ? PreviewWindowBounds.PaneGap : 0;
        _view.Pane.Visibility = _view.CaptionRow.Visibility = IsActive ? Visibility.Visible : Visibility.Collapsed;
        _view.Button.IsChecked = IsActive;
        _rail.SetComparing(IsActive);
    }
}
