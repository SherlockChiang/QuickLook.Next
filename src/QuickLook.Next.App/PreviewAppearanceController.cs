using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewAppearanceController(
    Window window,
    FrameworkElement RootGrid,
    Border PreviewRoot,
    Border AnimatedImagePreviewRoot,
    PreviewWindowLayout layout,
    DispatcherQueue dispatcherQueue,
    Func<string?> getAnimationSetting,
    Action refreshPresenters,
    Action onThemeChanged)
{
    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibilitySettings = new();

    public bool IsHighContrast => _accessibilitySettings.HighContrast;

    public bool PrefersReducedTransparency
        => PreviewAppearancePolicy.PrefersReducedTransparency(IsHighContrast, _uiSettings.AdvancedEffectsEnabled);

    public bool PrefersReducedMotion
        => PreviewAppearancePolicy.PrefersReducedMotion(
            IsHighContrast,
            getAnimationSetting(),
            _uiSettings.AnimationsEnabled);

    public (bool HighContrast, Color Background, Color Foreground) GetHighContrastPalette()
        => (IsHighContrast, _uiSettings.GetColorValue(UIColorType.Background), _uiSettings.GetColorValue(UIColorType.Foreground));

    public void Attach()
    {
        TrySetBackdrop();
        try { _uiSettings.ColorValuesChanged += (_, _) => dispatcherQueue.TryEnqueue(ApplyAccessibilityVisuals); }
        catch (Exception ex) { DiagLog.Write("App", "UI color notifications unavailable: " + ex.Message); }
        try { _accessibilitySettings.HighContrastChanged += (_, _) => dispatcherQueue.TryEnqueue(ApplyAccessibilityVisuals); }
        catch (Exception ex) { DiagLog.Write("App", "high contrast notifications unavailable: " + ex.Message); }
        RootGrid.ActualThemeChanged += (_, _) =>
        {
            UpdateTitleBarColors();
            ApplyImageLetterboxBackgrounds();
            onThemeChanged();
        };
        UpdateTitleBarColors();
        ApplyImageLetterboxBackgrounds();
    }

    private void ApplyAccessibilityVisuals()
    {
        TrySetBackdrop();
        ApplyImageLetterboxBackgrounds();
        UpdateTitleBarColors();
        refreshPresenters();
    }

    private void TrySetBackdrop()
    {
        try
        {
            window.SystemBackdrop = PrefersReducedTransparency ? null : new MicaBackdrop();
        }
        catch
        {
            window.SystemBackdrop = null;
        }
    }

    private void ApplyImageLetterboxBackgrounds()
    {
        Brush? background = null;
        try
        {
            string themeKey = PreviewAppearancePolicy.ResolveThemeDictionaryKey(
                IsHighContrast,
                RootGrid.ActualTheme == ElementTheme.Light);
            if (RootGrid.Resources.ThemeDictionaries[themeKey] is ResourceDictionary themeResources)
            {
                string brushKey = PreviewAppearancePolicy.ResolveLetterboxBrushKey(PrefersReducedTransparency);
                background = themeResources[brushKey] as Brush;
            }
        }
        catch { }

        background ??= new SolidColorBrush(PrefersReducedTransparency
            ? RootGrid.ActualTheme == ElementTheme.Light ? Colors.White : ColorHelper.FromArgb(255, 31, 31, 31)
            : Microsoft.UI.Colors.Transparent);
        PreviewRoot.Background = background;
        AnimatedImagePreviewRoot.Background = background;
    }

    private void UpdateTitleBarColors()
    {
        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var titleBar = layout.GetAppWindow().TitleBar;
                if (IsHighContrast)
                {
                    titleBar.ButtonForegroundColor = null;
                    titleBar.ButtonHoverForegroundColor = null;
                    titleBar.ButtonHoverBackgroundColor = null;
                    titleBar.ButtonPressedForegroundColor = null;
                    titleBar.ButtonPressedBackgroundColor = null;
                    titleBar.ButtonInactiveForegroundColor = null;
                    titleBar.ButtonInactiveBackgroundColor = null;
                    titleBar.ButtonBackgroundColor = null;
                    return;
                }

                bool isDark = RootGrid.ActualTheme == ElementTheme.Dark;
                if (isDark)
                {
                    titleBar.ButtonForegroundColor = Colors.White;
                    titleBar.ButtonHoverForegroundColor = Colors.White;
                    titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF);
                    titleBar.ButtonPressedForegroundColor = Colors.White;
                    titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x3F, 0xFF, 0xFF, 0xFF);
                    titleBar.ButtonInactiveForegroundColor = Colors.DarkGray;
                    titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
                }
                else
                {
                    titleBar.ButtonForegroundColor = Colors.Black;
                    titleBar.ButtonHoverForegroundColor = Colors.Black;
                    titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x1F, 0, 0, 0);
                    titleBar.ButtonPressedForegroundColor = Colors.Black;
                    titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x3F, 0, 0, 0);
                    titleBar.ButtonInactiveForegroundColor = Colors.Gray;
                    titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
                }

                titleBar.ButtonBackgroundColor = Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "Failed to customize title bar: " + ex.Message);
        }
    }
}
