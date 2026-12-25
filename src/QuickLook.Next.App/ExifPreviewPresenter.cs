using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class ExifPreviewPresenter
{
    private readonly PreviewDetailList _detailsList;
    private readonly ScrollViewer _scrollViewer;
    private readonly FrameworkElement _emptyPanel;
    private readonly TextBlock _unavailableText;
    private readonly FrameworkElement _mapsButton;
    private readonly TextBlock _statusText;
    private readonly FrameworkElement _statusBar;
    private double? _latitude;
    private double? _longitude;
    private double _scrollOffset;

    public ExifPreviewPresenter(
        PreviewDetailList detailsList,
        ScrollViewer scrollViewer,
        FrameworkElement emptyPanel,
        TextBlock unavailableText,
        FrameworkElement mapsButton,
        TextBlock statusText,
        FrameworkElement statusBar)
    {
        _detailsList = detailsList;
        _scrollViewer = scrollViewer;
        _emptyPanel = emptyPanel;
        _unavailableText = unavailableText;
        _mapsButton = mapsButton;
        _statusText = statusText;
        _statusBar = statusBar;
    }

    public bool HasLocation
        => _latitude is { } latitude
            && _longitude is { } longitude
            && latitude >= -90
            && latitude <= 90
            && longitude >= -180
            && longitude <= 180;

    public void Reset()
    {
        if (_scrollViewer.Visibility == Visibility.Visible)
            _scrollOffset = _scrollViewer.VerticalOffset;
        _latitude = null;
        _longitude = null;
        _detailsList.Show([]);
        _scrollViewer.Visibility = Visibility.Collapsed;
        // The tab may stay open while the next image loads; do not claim that it has no data yet.
        _emptyPanel.Visibility = Visibility.Collapsed;
        _mapsButton.Visibility = Visibility.Collapsed;
    }

    public void ShowUnavailable()
    {
        Reset();
        _unavailableText.Text = UiStrings.NoExifData;
        _emptyPanel.Visibility = Visibility.Visible;
    }

    public void Render(ImageMetadata metadata)
    {
        var rows = ImageMetadataRows.Build(metadata);
        if (rows.Count > 0)
            RenderRows(rows, metadata.Latitude, metadata.Longitude);
        else
            ShowUnavailable();
    }

    private void RenderRows(IReadOnlyList<PreviewDetail> rows, double? latitude, double? longitude)
    {
        _latitude = latitude;
        _longitude = longitude;
        _detailsList.Show(rows);
        _mapsButton.Visibility = HasLocation ? Visibility.Visible : Visibility.Collapsed;
        _emptyPanel.Visibility = Visibility.Collapsed;
        _scrollViewer.Visibility = Visibility.Visible;
        // Keep the same values in view while the user compares images. Always set the offset, because
        // a collapsed viewer remembers the one it had before the preview was closed.
        _scrollViewer.UpdateLayout();
        _scrollViewer.ChangeView(null, _scrollOffset, null, disableAnimation: true);
    }

    /// <summary>Closing the preview ends the comparison.</summary>
    public void ForgetScrollPosition() => _scrollOffset = 0;

    public void OpenLocationInGoogleMaps()
    {
        if (!HasLocation || _latitude is not { } latitude || _longitude is not { } longitude)
            return;

        MapLocation location = ExifMapLocation.NormalizeForGoogleMaps(latitude, longitude);
        string query = location.ToQueryString();
        string url = "https://www.google.com/maps/search/?api=1&query=" + Uri.EscapeDataString(query);

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "open EXIF location failed: " + ex.Message);
            _statusText.Text = UiStrings.Get("OpenImageLocationFailed");
            _statusBar.Visibility = Visibility.Visible;
        }
    }
}
