using System.IO;
using Microsoft.UI.Xaml;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewTrayShellController(
    FrameworkElement RootGrid,
    Func<nint> getWindowHandle,
    PreviewWindowLayout layout,
    PreviewWindowController windowController,
    NativeBridge native,
    Func<bool> isPreviewVisible,
    Action showPreview,
    Action<string> setStatus,
    Func<Task> stopPreviewServicesAsync,
    Action applyPreviewSettings,
    Action<NativeIntent> onNativeIntent)
{
    private bool _exiting;
    private TrayIconManager? _trayIcon;
    private SettingsWindow? _settingsWindow;

    public bool IsSettingsWindowOpen => _settingsWindow is not null;

    public void EnsureTrayIcon()
    {
        _trayIcon ??= new TrayIconManager(
            getWindowHandle(),
            ResolveTrayIconPath,
            showPreview,
            ShowSettingsWindow,
            ExitApp,
            setStatus);
        _trayIcon.Ensure();
    }

    private void ShowSettingsWindow()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(
                ResolveAppIconPath,
                OnSettingsChanged,
                () => native.LastHookFailure ?? native.HookStatus,
                RetryNativeHook);
            _settingsWindow.Closed += (_, _) =>
            {
                _settingsWindow = null;
                windowController.ApplyConfiguredLevel(isPreviewVisible());
            };
        }
        _settingsWindow.Activate();
    }

    private bool RetryNativeHook()
    {
        try
        {
            native.Stop();
            native.Start(onNativeIntent);
            setStatus(UiStrings.Ready);
            DiagLog.Write("App", "native hook restarted from settings");
            return true;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "native hook retry failed: " + ex.Message);
            return false;
        }
    }

    private void OnSettingsChanged()
    {
        RefreshTrayIcon();
        windowController.ApplyConfiguredLevel(isPreviewVisible());
        applyPreviewSettings();
    }

    public void RemoveTrayIcon()
        => _trayIcon?.Remove();

    public void ApplyWindowIcon()
    {
        string iconPath = ResolveAppIconPath();
        if (!File.Exists(iconPath))
            return;

        try { layout.GetAppWindow().SetIcon(iconPath); }
        catch (Exception ex) { DiagLog.Write("App", "window icon failed: " + ex.Message); }
    }

    public void RefreshTrayIcon()
        => _trayIcon?.Refresh();

    public async void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try { _settingsWindow?.Close(); }
        catch (Exception ex) { DiagLog.Write("App", "settings close failed: " + ex); }
        await stopPreviewServicesAsync();
        try { Application.Current.Exit(); }
        catch (Exception ex) { DiagLog.Write("App", "graceful exit failed: " + ex); }
    }

    public static async Task RepairAutoStartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(2000, cancellationToken).ConfigureAwait(false);
            await AutoStart.RepairIfConfiguredAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "deferred autostart repair failed: " + ex.Message);
        }
    }

    private string ResolveAppIconPath()
        => System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "QuickLookNext.ico");

    private string ResolveTrayIconPath()
        => System.IO.Path.Combine(
            AppContext.BaseDirectory,
            "Assets",
            PreviewAppearancePolicy.ResolveTrayIconFileName(RootGrid.ActualTheme == ElementTheme.Light));
}
