using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>A timestamp immediately, then the nearest picture once the pointer settles.</summary>
internal sealed class VideoHoverPreview(Border card, Image image, TextBlock label)
{
    private readonly Dictionary<long, ImageSource> _cache = [];
    private CancellationTokenSource? _pending;
    private long _bucket = -1;
    private bool _unavailable;

    public void Reset()
    {
        Hide();
        _cache.Clear();
        _unavailable = false;
    }

    public void Hide()
    {
        _pending?.Cancel();
        _pending = null;
        _bucket = -1;
        image.Source = null;
        card.Visibility = Visibility.Collapsed;
    }

    public void Move(VideoFrameReader reader, TimeSpan at, TimeSpan duration, (int Width, int Height) size,
        double x, double width)
    {
        label.Text = MediaPlaybackPolicy.FormatTime(at, duration);
        card.Visibility = Visibility.Visible;
        double cardWidth = Math.Max(72, size.Width + 10);
        card.Width = cardWidth;
        image.Height = _unavailable ? 0 : size.Height;
        Canvas.SetLeft(card, Math.Clamp(x - cardWidth / 2, 0, Math.Max(0, width - cardWidth)));
        Canvas.SetTop(card, -image.Height - 42);

        long bucket = (long)at.TotalMilliseconds / VideoFramePolicy.BucketMs;
        if (_bucket == bucket || _unavailable)
            return;
        _bucket = bucket;
        _pending?.Cancel();
        _pending = null;
        image.Source = _cache.GetValueOrDefault(bucket);
        if (image.Source is null)
            _ = LoadAsync(reader, at, size, bucket);
    }

    private async Task LoadAsync(VideoFrameReader reader, TimeSpan at, (int Width, int Height) size, long bucket)
    {
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        _pending = request;
        try
        {
            await Task.Delay(90, request.Token);
            var pixels = await reader.ReadAsync(at, size.Width, size.Height, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (PreviewHeroPresenter.CreateBitmapSource(pixels) is { } source)
            {
                // At most 24 small thumbnails (~2 MiB of pixels), scoped to one playback session.
                if (_cache.Count >= 24)
                    _cache.Remove(_cache.Keys.First());
                image.Source = _cache[bucket] = source;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_pending, request))
            {
                _unavailable = true;
                image.Height = 0;
                Canvas.SetTop(card, -42);
                DiagLog.Write("App", $"video thumbnail unavailable: {ex.HResult:X8}");
            }
        }
        finally
        {
            if (ReferenceEquals(_pending, request))
                _pending = null;
        }
    }
}
