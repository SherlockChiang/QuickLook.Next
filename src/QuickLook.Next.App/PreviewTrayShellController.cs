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
    Func<bool> prefersReducedMotion,
    Action showPreview,
    Action<string> setStatus,
    Action stopDisplayTracker,
    Action disposeKeyboardHook,
    Action stopHosts,
    Action updateAnimationPlaybackButton,
    Action<NativeIntent> onNativeIntent,
    Func<AnimatedImagePreviewPresenter?> getAnimatedPresenter,
    Func<TextPreviewPresenter?> getTextPresenter)
{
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

    public void ShowSettingsWindow()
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

    public bool RetryNativeHook()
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

    public void OnSettingsChanged()
    {
        RefreshTrayIcon();
        windowController.ApplyConfiguredLevel(isPreviewVisible());
        if (prefersReducedMotion())
            getAnimatedPresenter()?.PausePlayback();
        updateAnimationPlaybackButton();
        getTextPresenter()?.ApplyTextPreferences(
            AppSettings.Current.TextWrapping,
            AppSettings.Current.TextSize,
            AppSettings.Current.TextLineNumbers);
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

    public void ShowTrayBalloon(string title, string message)
        => _trayIcon?.ShowBalloon(title, message);

    public void ExitApp()
    {
        stopDisplayTracker();
        RemoveTrayIcon();
        _settingsWindow?.Close();
        disposeKeyboardHook();
        native.Stop();
        stopHosts();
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

    public string ResolveAppIconPath()
        => System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "QuickLookNext.ico");

    public string ResolveTrayIconPath()
        => System.IO.Path.Combine(
            AppContext.BaseDirectory,
            "Assets",
            PreviewRevealPolicy.ResolveTrayIconFileName(RootGrid.ActualTheme == ElementTheme.Light));
}
