using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>What can be done with the shown file, whatever its kind: one button and one menu for all previews.</summary>
internal sealed partial class FileCommandBar : UserControl
{
    private PreviewFileActions? _files;
    private PreviewImageInput? _images;
    private ImageCompareController? _compare;
    private MediaPreviewPresenter? _media;
    private PdfTextSelection? _pdfText;
    private readonly string _copyImageText;
    private Action? _copyImage;
    private Action<bool>? _keepView;
    private PreviewDialogs? _dialogs;
    private UIElement? _content;
    private UIElement? _listing;
    private UIElement? _menuTarget;
    private object? _focusBefore;
    private string? _path;
    private bool _isFile;
    private string? _app;
    private double _headerWidth;

    public event Action<bool>? PinChanged;
    public PreviewShare Share { private get; set; } = null!;
    public ArchiveExtractCommand Extract { private get; set; } = null!;
    public ImageBackgroundController Backgrounds { get; set; } = null!;
    private readonly (ImageBackground Background, RadioMenuFlyoutItem Item)[] _backgroundItems;
    private FileTransferOffer? _single;
    private FileTransferOffer? _group;

    public FileCommandBar()
    {
        InitializeComponent();
        ShowPin(false);
        _copyImageText = CopyImageItem.Text;
        string more = UiStrings.Get("FileCommandsMore");
        AutomationProperties.SetName(MoreButton, more);
        ToolTipService.SetToolTip(MoreButton, more);
        ShareItem.Text = UiStrings.Get("ShareCurrent");
        CopyFrameItem.Text = UiStrings.Get("CopyVideoFrame");
        CopyTextItem.Text = UiStrings.Get("CopySelectedImageText");
        SelectAllTextItem.Text = UiStrings.Get("SelectAllText");
        BackgroundItem.Text = UiStrings.Get("ImageBackgroundMenu");
        _backgroundItems =
        [
            (ImageBackground.Window, WindowBackgroundItem),
            (ImageBackground.Checkerboard, CheckerboardBackgroundItem),
            (ImageBackground.White, WhiteBackgroundItem),
            (ImageBackground.Black, BlackBackgroundItem),
        ];
        foreach (var (background, item) in _backgroundItems)
        {
            item.Text = ImageBackgroundController.NameOf(background);
            item.Click += (_, _) => Backgrounds.Show(background);
        }
    }

    /// <param name="content">Takes the focus after the menu if nothing had it before.</param>
    /// <param name="surfaces">Where a right click opens the same menu.</param>
    public void Attach(
        PreviewFileActions files, PreviewDialogs dialogs, PreviewImageInput images, ImageCompareController compare,
        MediaPreviewPresenter media, PdfTextSelection pdfText,
        Action copyImage, Action<bool> keepView, FrameworkElement header, UIElement content, UIElement listing,
        UIElement[] surfaces)
    {
        (_listing, _compare, _pdfText) = (listing, compare, pdfText);
        (_files, _dialogs, _images, _media, _copyImage, _keepView) = (files, dialogs, images, media, copyImage, keepView);
        _content = content;
        foreach (UIElement surface in surfaces)
            surface.ContextRequested += OnContextRequested;
        header.SizeChanged += (_, e) =>
        {
            _headerWidth = e.NewSize.Width;
            ShowApp();
        };
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        bool pinned = PinButton.IsChecked == true;
        ShowPin(pinned);
        PinChanged?.Invoke(pinned);
    }

    private void ShowPin(bool pinned)
    {
        PinButton.IsChecked = pinned;
        PinIcon.Glyph = pinned ? "\uE77A" : "\uE718";
        string label = UiStrings.Get(pinned ? "UnpinPreviewWindow" : "PinPreviewWindow");
        AutomationProperties.SetName(PinButton, label);
        ToolTipService.SetToolTip(PinButton, label + " (Ctrl+Shift+P)");
    }

    public void Dismiss() => FileMenu.Hide();

    /// <summary>The program is looked up while the file loads. The registry can take 20 ms.</summary>
    public async void Follow(string? path)
    {
        _path = path;
        _isFile = false;
        _app = null;
        Visibility = path is null ? Visibility.Collapsed : Visibility.Visible;
        if (path is null)
        {
            ShowPin(false);
            return;
        }
        (bool isFile, string? app) = await Task.Run<(bool, string?)>(() =>
        {
            try { return File.Exists(path) ? (true, ShellFileLauncher.FindDefaultApp(path)) : (false, null); }
            catch (Exception ex)
            {
                DiagLog.Write("App", "default program unavailable: " + ex.GetType().Name);
                return (true, null);
            }
        });
        if (_path != path)
            return;
        _isFile = isFile;
        _app = app;
        ShowApp();
    }

    /// <summary>In a narrow window the name of the file needs the space more than the name of the program.</summary>
    private void ShowApp()
    {
        string open = UiStrings.Get("OpenFile");
        string text = _app is null ? open : UiStrings.Format(UiStrings.Get("OpenFileWithFormat"), _app);
        OpenItem.Text = text;
        OpenText.Text = _headerWidth >= 860 ? text : open;
        OpenText.Visibility = _headerWidth >= 620 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(OpenButton, text);
        ToolTipService.SetToolTip(OpenButton, text + " (Enter)");
    }

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (_path is null)
            return;
        e.Handled = true;
        _menuTarget = sender;
        var options = new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        if (e.TryGetPosition(sender, out Windows.Foundation.Point position))
            options.Position = position;
        FileMenu.ShowAt(sender, options);
    }

    private void OnMenuOpening(object sender, object e)
    {
        _focusBefore = FocusManager.GetFocusedElement(XamlRoot);
        static void Show(UIElement item, bool show) => item.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _single = Share.Capture(group: false);
        _group = Share.Capture(group: true);
        Show(ShareItem, _single is not null);
        Show(ExtractItem, _single is { FromArchive: true });
        Show(ShareGroupItem, _group is not null);
        if (_group is not null)
            ShareGroupItem.Text = UiStrings.Format(UiStrings.Get("ShareSelection"), _group.Paths.Count);
        bool image = _images!.Active is not null;
        foreach (UIElement item in (ReadOnlySpan<UIElement>)[CopyImageItem, SaveImageItem, SelectRegionItem, ImageSeparator, RotateRightItem, RotateLeftItem, KeepViewItem])
            Show(item, image);
        CopyImageItem.Text = _images.Selection!.HasArea ? UiStrings.Get("CopyImageRegion")
            : _images.Text!.IsActive ? UiStrings.Get("CopyImageRegionText") : _copyImageText;
        SaveImageItem.Text = UiStrings.Get(_images.Selection.HasArea ? "SaveImageRegionAs" : "SaveImageAs");
        SelectRegionItem.IsChecked = _images.Selection.IsActive;
        // An animation has its frames in the App only, where nothing reads them.
        Show(RecognizeTextItem, image && _images.Active is not AnimatedImagePreviewPresenter);
        RecognizeTextItem.IsChecked = _images.Text!.IsActive;
        Show(BackgroundItem, image && Backgrounds.IsAvailable);
        foreach (var (background, item) in _backgroundItems)
            item.IsChecked = background == Backgrounds.Current;
        Show(CompareItem, image && _compare!.IsAvailable);
        CompareItem.IsChecked = _compare!.IsActive;
        Show(CopyFrameItem, _media!.CanCopyFrame);
        Show(CopyTextItem, _pdfText!.IsAvailable && _pdfText.HasSelection);
        Show(SelectAllTextItem, _pdfText.IsAvailable);
        Show(TextSeparator, _pdfText.IsAvailable);
        foreach (UIElement item in (ReadOnlySpan<UIElement>)[CopyFileItem, OpenWithItem, DeleteSeparator, DeleteItem])
            Show(item, _isFile);
        // Copying and deleting need the preview that belongs to the name in the title.
        CopyFileItem.IsEnabled = CopyPathItem.IsEnabled = _files!.IsReady;
        DeleteItem.IsEnabled = _files.CanDelete;
        // In a listing the key could be meant for the chosen row, so it does nothing there.
        DeleteItem.KeyboardAcceleratorTextOverride = _listing!.Visibility == Visibility.Visible ? "" : "Del";
    }

    private void OnMenuClosed(object sender, object e)
    {
        // The delete command has already moved the focus to its question.
        if (!_dialogs!.IsOpen)
            ReturnFocus();
        _menuTarget = null;
    }

    /// <summary>
    /// Without a focused control before the menu, the focus would land on the first button, and Space
    /// would press it instead of closing the preview.
    /// </summary>
    private void ReturnFocus()
    {
        if (_focusBefore is Control or TextBlock or RichTextBlock || (_menuTarget ?? _content) is not { } target)
            return;
        target.IsTabStop = true;
        target.Focus(FocusState.Programmatic);
        target.IsTabStop = false;
    }

    /// <summary>What a key asks for. False leaves the key to others.</summary>
    public bool TryRun(FileKeyCommand command)
    {
        if (_path is null || (command == FileKeyCommand.Delete && !_isFile))
            return false;
        switch (command)
        {
            case FileKeyCommand.Open: _ = _files!.OpenAsync(_path); break;
            case FileKeyCommand.CopyPath: _files!.CopyPath(); break;
            case FileKeyCommand.Delete:
                _focusBefore = FocusManager.GetFocusedElement(XamlRoot);
                Delete();
                break;
            default: return false;
        }
        return true;
    }

    private async void Delete()
    {
        if (!_files!.CanDelete)
            return;
        await _files.DeleteAsync();
        ReturnFocus();
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => _ = _files!.OpenAsync(_path);
    private void OnOpenWithClick(object sender, RoutedEventArgs e) => _ = _files!.OpenAsync(_path, chooseApp: true);
    private void OnRevealClick(object sender, RoutedEventArgs e) => _ = _files!.RevealAsync(_path);
    private void OnCopyImageClick(object sender, RoutedEventArgs e) => _copyImage!();
    private void OnSaveImageClick(object sender, RoutedEventArgs e) => _ = _images!.Selection!.SaveAsync();
    private void OnSelectRegionClick(object sender, RoutedEventArgs e) => _images!.Selection!.Toggle();
    private void OnRecognizeTextClick(object sender, RoutedEventArgs e) => _images!.Text!.Toggle();
    private void OnCopyFrameClick(object sender, RoutedEventArgs e) => _media!.TryCopyFrame();
    private void OnCopyTextClick(object sender, RoutedEventArgs e) => _pdfText!.Copy();
    private void OnSelectAllTextClick(object sender, RoutedEventArgs e) => _pdfText!.SelectAll();
    private void OnShareClick(object sender, RoutedEventArgs e) => _ = Share.ShowAsync(_single);
    private void OnShareGroupClick(object sender, RoutedEventArgs e) => _ = Share.ShowAsync(_group);
    private void OnExtractClick(object sender, RoutedEventArgs e) => _ = Extract.RunAsync(_single);
    private void OnCopyFileClick(object sender, RoutedEventArgs e) => _ = _files!.CopyAsync();
    private void OnCopyPathClick(object sender, RoutedEventArgs e) => _files!.CopyPath();
    private void OnRotateRightClick(object sender, RoutedEventArgs e) => _images!.Active?.Rotate(1);
    private void OnRotateLeftClick(object sender, RoutedEventArgs e) => _images!.Active?.Rotate(-1);
    private void OnCompareClick(object sender, RoutedEventArgs e) => _ = _compare!.ToggleAsync();
    private void OnKeepViewClick(object sender, RoutedEventArgs e) => _keepView!(KeepViewItem.IsChecked);
    private void OnDeleteClick(object sender, RoutedEventArgs e) => Delete();
}
