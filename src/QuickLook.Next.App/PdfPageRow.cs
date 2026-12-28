using System.ComponentModel;
using Microsoft.UI.Xaml.Media;

namespace QuickLook.Next.App;

/// <summary>A page in the list of pages.</summary>
public sealed partial class PdfPageRow(int index, int count, double width, double height) : INotifyPropertyChanged
{
    // The line around the picture.
    private const double Line = 2;
    private ImageSource? _picture;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Index => index;
    public string Number => (index + 1).ToString();
    public double Width => width + Line;
    public double Height => height + Line;

    public ImageSource? Picture
    {
        get => _picture;
        set
        {
            _picture = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Picture)));
        }
    }

    // What a screen reader says.
    public override string ToString() => UiStrings.Format(UiStrings.PdfPageAccessibleNameFormat, index + 1, count);
}
