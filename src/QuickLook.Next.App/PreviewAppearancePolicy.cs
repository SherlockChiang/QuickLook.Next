namespace QuickLook.Next.App;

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

    public static string ResolveThemeDictionaryKey(bool isHighContrast, bool isLightTheme)
        => isHighContrast
            ? "HighContrast"
            : isLightTheme ? "Light" : "Dark";

    public static string ResolveLetterboxBrushKey(bool prefersReducedTransparency)
        => prefersReducedTransparency ? "PreviewSurfaceBrush" : "PreviewHeroSurfaceBrush";

    public static string ResolveTrayIconFileName(bool isLightTheme)
        => isLightTheme ? "QuickLookNextLight.ico" : "QuickLookNextDark.ico";
}
