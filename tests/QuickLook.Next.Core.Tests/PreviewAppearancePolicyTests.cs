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
    [InlineData(true, true, "HighContrast")]
    [InlineData(true, false, "HighContrast")]
    [InlineData(false, true, "Light")]
    [InlineData(false, false, "Dark")]
    public void ResolveThemeDictionaryKeySelectsExpectedTheme(
        bool isHighContrast,
        bool isLightTheme,
        string expected)
        => Assert.Equal(expected, PreviewAppearancePolicy.ResolveThemeDictionaryKey(isHighContrast, isLightTheme));

    [Theory]
    [InlineData(true, "PreviewSurfaceBrush")]
    [InlineData(false, "PreviewHeroSurfaceBrush")]
    public void ResolveLetterboxBrushKeySelectsOpaqueOrTranslucentBrush(
        bool prefersReducedTransparency,
        string expected)
        => Assert.Equal(expected, PreviewAppearancePolicy.ResolveLetterboxBrushKey(prefersReducedTransparency));

    [Theory]
    [InlineData(true, "QuickLookNextLight.ico")]
    [InlineData(false, "QuickLookNextDark.ico")]
    public void ResolveTrayIconFileName_selects_theme_variant(
        bool isLightTheme,
        string expected)
        => Assert.Equal(expected, PreviewAppearancePolicy.ResolveTrayIconFileName(isLightTheme));
}
