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
        Assert.Equal(75, defaults.Appearance.ScalePercent);
        Assert.False(defaults.Appearance.TwoLines);
        Assert.True(defaults.Appearance.HideTranslation);
        Assert.True(defaults.Appearance.HideRomanization);
        Assert.Equal(HotModifiers.Control, defaults.Behavior.MiniPlayerModifier);
        Assert.False(defaults.Behavior.LaunchAtLogin);
    }
}
