using System.ComponentModel;
using Microsoft.UI.Xaml;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>A title in the list of a table of contents.</summary>
public sealed partial class PdfOutlineRow(int item, PdfOutlineItem title, bool hasChildren) : INotifyPropertyChanged
{
    private const double LevelIndent = 14;
    // Deeper titles would have no room left.
    private const int MaxIndentedLevel = 6;
    private bool _isOpen;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The position in the table of contents.</summary>
    public int Item => item;
    public string Title => title.Title;
    public bool HasChildren => hasChildren;
    public Thickness Indent => new(Math.Min(title.Level, MaxIndentedLevel) * LevelIndent, 0, 0, 0);
    /// <summary>Some titles lead nowhere, or out of the document.</summary>
    public double Opacity => title.PageIndex is null ? 0.6 : 1;
    public string Chevron => IsOpen ? "\uE70D" : "\uE76C";
    public string ToggleName => UiStrings.Get(IsOpen ? "PdfOutlineCollapse" : "PdfOutlineExpand");

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_isOpen == value)
                return;
            _isOpen = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Chevron)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToggleName)));
        }
    }

    // What a screen reader says.
    public override string ToString() => Title;
}
