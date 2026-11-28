using Sill.Contracts;
using Xunit;

namespace Sill.App.Tests;

public sealed class FoundationSmokeTests
{
    [Fact]
    public void DefaultSettings_HonorLockedUserProductDecisions()
    {
        var defaults = AppSettings.CreateDefault();
        Assert.Equal(GlassShape.FlushBottomTab, defaults.Appearance.Shape);
        Assert.Equal(VanishStyle.SlideIntoBezel, defaults.Appearance.Vanish);
        Assert.Equal(IslandDockMode.Bottom, defaults.Appearance.DockMode);
        Assert.Equal(100, defaults.Appearance.ScalePercent);
        Assert.True(defaults.Appearance.GlassBlurEnabled);
        Assert.Equal(AppearanceSettings.DefaultGlassTintArgb, defaults.Appearance.GlassTintArgb);
        Assert.Equal(ThemeMode.System, defaults.Appearance.Theme);
        Assert.Null(defaults.Appearance.FloatingNormalizedX);
        Assert.Null(defaults.Appearance.FloatingNormalizedY);
        Assert.Equal(0.5, AppearanceSettings.DefaultFloatingNormalizedX);
        Assert.Equal(0.85, AppearanceSettings.DefaultFloatingNormalizedY);
        Assert.False(defaults.Appearance.TwoLines);
        Assert.True(defaults.Appearance.HideTranslation);
        Assert.True(defaults.Appearance.HideRomanization);
        Assert.Equal(HotModifiers.Control, defaults.Behavior.MiniPlayerModifier);
        Assert.False(defaults.Behavior.LaunchAtLogin);
    }
}
