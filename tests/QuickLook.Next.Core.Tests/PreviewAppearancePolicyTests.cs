using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewAppearancePolicyTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public void PrefersReducedTransparencyRespectsHighContrastAndAdvancedEffects(
        bool isHighContrast,
        bool advancedEffectsEnabled,
        bool expected)
        => Assert.Equal(expected, PreviewAppearancePolicy.PrefersReducedTransparency(isHighContrast, advancedEffectsEnabled));

    [Theory]
    [InlineData(true, "always", true, true)]
    [InlineData(true, "auto", true, true)]
    [InlineData(false, "always", false, true)]
    [InlineData(false, "always", false, false)]
    [InlineData(false, "still", true, true)]
    [InlineData(false, "auto", false, true)]
    [InlineData(false, "auto", true, false)]
    [InlineData(false, null, false, true)]
    [InlineData(false, null, true, false)]
    public void PrefersReducedMotionResolvesOverrideAndSystemSetting(
        bool isHighContrast,
        string? animationSetting,
        bool animationsEnabled,
        bool expected)
    {
        bool actual = PreviewAppearancePolicy.PrefersReducedMotion(isHighContrast, animationSetting, animationsEnabled);
        if (!isHighContrast && animationSetting == "always")
            Assert.False(actual);
        else
            Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(true, true, true, "HighContrast")]
    [InlineData(true, false, false, "HighContrast")]
    [InlineData(false, true, true, "Backdrop")]
    [InlineData(false, true, false, "Backdrop")]
    [InlineData(false, false, true, "Light")]
    [InlineData(false, false, false, "Dark")]
    public void Window_background_uses_the_active_backdrop_or_an_accessible_solid_color(
        bool isHighContrast,
        bool hasBackdrop,
        bool isLightTheme,
        string expected)
        => Assert.Equal(expected, PreviewAppearancePolicy.ResolveWindowBackground(
            isHighContrast, hasBackdrop, isLightTheme).ToString());

    [Theory]
    [InlineData(true, "QuickLookNextLight.ico")]
    [InlineData(false, "QuickLookNextDark.ico")]
    public void ResolveTrayIconFileName_selects_theme_variant(
        bool isLightTheme,
        string expected)
        => Assert.Equal(expected, PreviewAppearancePolicy.ResolveTrayIconFileName(isLightTheme));
}
