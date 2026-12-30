using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace QuickLook.Next.App;

/// <summary>One file of the selection as the file grid shows it. Everything but the name arrives later.</summary>
public sealed class SelectionIndexItem(string path) : INotifyPropertyChanged
{
    private ImageSource? _picture;
    private string _glyph = ListingRow.GlyphFor(path, isFolder: false);
    private string _facts = TypeOf(path);
    private ThumbnailFileSnapshot? _shown;
    private string _dimensions = "";
    private int _pick;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path { get; } = path;
    public string Name { get; } = System.IO.Path.GetFileName(path) is { Length: > 0 } name ? name : path;

    /// <summary>The tile that shows this file now. While the list moves, the last one may be given up later.</summary>
    internal object? Tile { get; set; }

    /// <summary>The tile has everything there is to show of the file as it was. Closing the grid may stop it halfway.</summary>
    internal bool Complete { get; set; }

    public bool IsFolder { get; private set; }

    public ImageSource? Picture
    {
        get => _picture;
        set
        {
            if (Set(ref _picture, value))
                Changed(nameof(PlaceholderVisibility));
        }
    }

    public string Glyph => _glyph;

    /// <summary>The type and the size in bytes.</summary>
    public string Facts => _facts;

    /// <summary>Width and height of an image, or nothing.</summary>
    public string Dimensions
    {
        get => _dimensions;
        set
        {
            if (Set(ref _dimensions, value))
                Changed(nameof(AccessibleName));
        }
    }

    /// <summary>Place in a comparison: 1 is left, 2 is right, and 0 is not chosen.</summary>
    public int Pick
    {
        get => _pick;
        set
        {
            if (!Set(ref _pick, value))
                return;
            Changed(nameof(PickNumber));
            Changed(nameof(PickVisibility));
        }
    }

    public string PickNumber => _pick.ToString();
    public Visibility PickVisibility => _pick > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlaceholderVisibility => Picture is null ? Visibility.Visible : Visibility.Collapsed;
    public string AccessibleName => string.Join(", ", new[] { Name, Facts, Dimensions }.Where(part => part.Length > 0));

    /// <summary>
    /// Another program may have changed the file. Then nothing that was known of it holds any more, but its old
    /// picture stays until the new one is there.
    /// </summary>
    internal void Follow(ThumbnailFileSnapshot file)
    {
        if (_shown == file)
            return;
        _shown = file;
        Complete = false;
        Dimensions = "";
        ShowFacts(string.Join(" · ", new[] { TypeOf(Path), PreviewMetadataFormatter.FormatBytes(file.Length) }
            .Where(part => part.Length > 0)));
    }

    /// <summary>The file is gone or only online now.</summary>
    internal void Forget()
    {
        if (_shown is null)
            return;
        _shown = null;
        Complete = false;
        Picture = null;
        Dimensions = "";
        ShowFacts(TypeOf(Path));
    }

    public void ShowFolder()
    {
        IsFolder = true;
        Set(ref _glyph, ListingRow.GlyphFor(Name, isFolder: true), nameof(Glyph));
        ShowFacts(UiStrings.FolderTypeDisplay);
    }

    private static string TypeOf(string path) => System.IO.Path.GetExtension(path).TrimStart('.').ToUpperInvariant();

    private void ShowFacts(string facts)
    {
        if (Set(ref _facts, facts, nameof(Facts)))
            Changed(nameof(AccessibleName));
    }

    // The name that a screen reader finds for the row.
    public override string ToString() => AccessibleName;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        Changed(name);
        return true;
    }

    private void Changed(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
