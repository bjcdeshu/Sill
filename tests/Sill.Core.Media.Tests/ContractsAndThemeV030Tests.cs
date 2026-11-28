#nullable enable
using System;
using Microsoft.Win32;
using Sill.Contracts;
using Sill.Core.Media;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class ContractsAndThemeV030Tests
{
    [Fact]
    public void ContractsDefaults_PreserveAdditiveCompatibilityAndV030Constants()
    {
        var app = new AppearanceSettings();
        Assert.Equal(ThemeMode.System, app.Theme);
        Assert.Equal(AppearanceSettings.DefaultGlassTintArgb, app.GlassTintArgb);
        Assert.Equal(35, AppearanceSettings.DefaultGlassOpacityPercent);
        Assert.Equal(0x5916161Au, AppearanceSettings.DefaultGlassTintArgb);
        Assert.Equal(0x8A16161Au, AppearanceSettings.LegacyDefaultGlassTintArgb);

        Assert.False(EnvironmentSnapshot.Default.AppsUseLightTheme);
        Assert.False(EnvironmentSnapshot.Default.SystemUsesLightTheme);
        Assert.Equal(3, UserState.CurrentSchemaVersion);
        Assert.Equal(3, UserState.SchemaVersionV030);
    }

    [Fact]
    public void SillTheme_IsLight_FollowsModeAndPerSurfaceOsFlags()
    {
        foreach (bool appsLight in new[] { false, true })
        {
            foreach (bool sysLight in new[] { false, true })
            {
                foreach (ThemeSurface surface in Enum.GetValues<ThemeSurface>())
                {
                    Assert.True(SillTheme.IsLight(ThemeMode.Light, appsLight, sysLight, surface));
                    Assert.False(SillTheme.IsLight(ThemeMode.Dark, appsLight, sysLight, surface));

                    bool expectedSystem = surface == ThemeSurface.Flyout ? sysLight : appsLight;
                    Assert.Equal(expectedSystem, SillTheme.IsLight(ThemeMode.System, appsLight, sysLight, surface));
                }
            }
        }
    }

    [Fact]
    public void SillTheme_ResolveGlassTintAndIslandTextColors_MapAutoTokensAndPreserveCustomColors()
    {
        var defaultApp = new AppearanceSettings(GlassTintArgb: AppearanceSettings.DefaultGlassTintArgb);
        Assert.Equal(0x59141418u, SillTheme.ResolveGlassTintArgb(defaultApp, isLight: false));
        Assert.Equal(0x59F6F8FCu, SillTheme.ResolveGlassTintArgb(defaultApp, isLight: true));

        // 100% solid mode maps to WOLED-safe #EDEFF3 in Light mode and #141418 in Dark mode
        var solidApp = new AppearanceSettings(GlassTintArgb: 0xFF16161Au);
        Assert.Equal(0xFF141418u, SillTheme.ResolveGlassTintArgb(solidApp, isLight: false));
        Assert.Equal(0xFFEDEFF3u, SillTheme.ResolveGlassTintArgb(solidApp, isLight: true));

        // Custom user RGB is honored verbatim in both themes
        var customTintApp = new AppearanceSettings(GlassTintArgb: 0x80204060u);
        Assert.Equal(0x80204060u, SillTheme.ResolveGlassTintArgb(customTintApp, isLight: false));
        Assert.Equal(0x80204060u, SillTheme.ResolveGlassTintArgb(customTintApp, isLight: true));

        // Default/legacy text colors adapt cleanly between Dark and Light glass
        IslandTextColors darkColors = SillTheme.ResolveIslandTextColors(defaultApp, isLight: false);
        Assert.Equal(SillPalette.DarkSungTextArgb, darkColors.SungArgb);
        Assert.Equal(SillPalette.DarkUnsungTextArgb, darkColors.UnsungArgb);
        Assert.Equal(SillPalette.DarkSecondaryTextArgb, darkColors.SecondaryArgb);

        IslandTextColors lightColors = SillTheme.ResolveIslandTextColors(defaultApp, isLight: true);
        Assert.Equal(SillPalette.LightSungTextArgb, lightColors.SungArgb);
        Assert.Equal(SillPalette.LightUnsungTextArgb, lightColors.UnsungArgb);
        Assert.Equal(SillPalette.LightSecondaryTextArgb, lightColors.SecondaryArgb);

        // Custom text colors pass through untouched
        var customTextApp = new AppearanceSettings(
            PrimaryTextArgb: 0xFFAAEEFFu,
            UnsungTextArgb: 0x66AAEEFFu,
            SecondaryTextArgb: 0xFF99BBCCu);
        IslandTextColors customResolved = SillTheme.ResolveIslandTextColors(customTextApp, isLight: true);
        Assert.Equal(0xFFAAEEFFu, customResolved.SungArgb);
        Assert.Equal(0x66AAEEFFu, customResolved.UnsungArgb);
        Assert.Equal(0xFF99BBCCu, customResolved.SecondaryArgb);

        foreach (int pct in new[] { 0, 20, 35, 50, 75, 100 })
        {
            uint encoded = SillTheme.WithGlassOpacityPercent(AppearanceSettings.DefaultGlassTintArgb, pct);
            Assert.Equal(pct, SillTheme.GlassOpacityPercent(encoded));
        }
    }

    [Fact]
    public void Win32EnvironmentWatcher_PersonalizeParserAndLiveHostThemeFlags_MatchRegistry()
    {
        var defaults = Win32EnvironmentWatcher.ParsePersonalizeFlags(_ => null);
        Assert.True(defaults.TransparencyEffectsAllowed);
        Assert.True(defaults.AppsUseLightTheme);
        Assert.False(defaults.SystemUsesLightTheme);

        var custom = Win32EnvironmentWatcher.ParsePersonalizeFlags(name => name switch
        {
            "EnableTransparency" => 0,
            "AppsUseLightTheme" => 0,
            "SystemUsesLightTheme" => 1,
            _ => null
        });
        Assert.False(custom.TransparencyEffectsAllowed);
        Assert.False(custom.AppsUseLightTheme);
        Assert.True(custom.SystemUsesLightTheme);

        Assert.True(Win32EnvironmentWatcher.IsThemeSettingChange("ImmersiveColorSet"));
        Assert.True(Win32EnvironmentWatcher.IsThemeSettingChange("WindowsThemeElement"));
        Assert.False(Win32EnvironmentWatcher.IsThemeSettingChange("UserPreferencesMask"));
        Assert.False(Win32EnvironmentWatcher.IsThemeSettingChange(null));

        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
        var expected = Win32EnvironmentWatcher.ParsePersonalizeFlags(n => key?.GetValue(n));

        using var watcher = new Win32EnvironmentWatcher();
        EnvironmentSnapshot snap = watcher.Current;
        Assert.Equal(expected.TransparencyEffectsAllowed, snap.TransparencyEffectsAllowed);
        Assert.Equal(expected.AppsUseLightTheme, snap.AppsUseLightTheme);
        Assert.Equal(expected.SystemUsesLightTheme, snap.SystemUsesLightTheme);
    }
}
