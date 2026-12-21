using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed record PreviewHeader(TextBlock Title, TextBlock Meta, TextBlock Kind, TextBlock Status);
internal sealed record PreviewDetails(
    TextBlock Dimensions, TextBlock Size, TextBlock Type, TextBlock Modified, TextBlock Path);

internal sealed class PreviewChromePresenter(
    Window window,
    PreviewCoordinator coordinator,
    PreviewInfoRailPresenter rail,
    PreviewHeader header,
    PreviewDetails details,
    TextBlock zoom,
    Action<ImageZoomPreset>? setZoomPreset = null)
{
    public void ShowLoading(string path)
    {
        window.Title = header.Title.Text = System.IO.Path.GetFileName(path);
        SetStatus(UiStrings.Format(UiStrings.OpeningFileFormat, window.Title));
    }

    public void Show(PreviewReady ready, bool showRasterTools)
    {
        var metadata = PreviewMetadataFormatter.Build(ready, coordinator.Session.CurrentPath, coordinator.CurrentProbe);
        window.Title = header.Title.Text = metadata.Title;
        header.Kind.Text = metadata.Kind;
        header.Meta.Text = metadata.BuildSummary(UiStrings.EmptyValue, UiStrings.PreviewModifiedMetadataFormat);
        rail.SetEnabled(showRasterTools);
        details.Dimensions.Text = metadata.Dimensions;
        details.Size.Text = metadata.Size;
        details.Type.Text = metadata.Type;
        details.Modified.Text = metadata.Modified;
        details.Path.Text = metadata.PathText;
    }

    public void ShowError(string title, string message)
    {
        header.Title.Text = title;
        header.Meta.Text = message;
        header.Kind.Text = UiStrings.ErrorKind;
        SetStatus(UiStrings.Format(UiStrings.Get("PreviewErrorStatusFormat"), message));
    }

    public void SetStatus(string status) => header.Status.Text = status;

    public void Reset()
    {
        window.Title = header.Title.Text = UiStrings.AppName;
        header.Meta.Text = UiStrings.Ready;
        header.Kind.Text = UiStrings.ReadyKind;
        rail.SetEnabled(false);
        details.Dimensions.Text = details.Size.Text = details.Type.Text =
            details.Modified.Text = details.Path.Text = UiStrings.EmptyValue;
        zoom.Text = UiStrings.FitZoom;
        setZoomPreset?.Invoke(ImageZoomPreset.Fit);
    }
}
