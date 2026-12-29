using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace QuickLook.Next.App;

public sealed class ImageFilmstripItem : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;

    public event PropertyChangedEventHandler? PropertyChanged;

    public required string Path { get; init; }
    public required string Name { get; init; }
    /// <summary>Tells files without a picture apart.</summary>
    public string Kind => System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();

    private string? _detail;
    public string Detail
    {
        get => _detail ?? Kind;
        set { _detail = value; OnPropertyChanged(); }
    }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value))
                return;
            _thumbnail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlaceholderVisibility));
        }
    }

    public Visibility PlaceholderVisibility => Thumbnail is null ? Visibility.Visible : Visibility.Collapsed;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
