namespace QuickLook.Next.App;

internal enum PreviewWindowBackground { Backdrop, HighContrast, Light, Dark }

internal static class PreviewAppearancePolicy
{
    public static bool PrefersReducedTransparency(bool isHighContrast, bool advancedEffectsEnabled)
        => isHighContrast || !advancedEffectsEnabled;

    public static bool PrefersReducedMotion(bool isHighContrast, string? animationSetting, bool animationsEnabled)
        => isHighContrast || animationSetting switch
        {
            "always" => false,
            "still" => true,
            _ => !animationsEnabled,
        };

    public static PreviewWindowBackground ResolveWindowBackground(
        bool isHighContrast, bool hasBackdrop, bool isLightTheme)
        => isHighContrast
            ? PreviewWindowBackground.HighContrast
            : hasBackdrop ? PreviewWindowBackground.Backdrop
            : isLightTheme ? PreviewWindowBackground.Light : PreviewWindowBackground.Dark;

    public static string ResolveTrayIconFileName(bool isLightTheme)
        => isLightTheme ? "QuickLookNextLight.ico" : "QuickLookNextDark.ico";
}
