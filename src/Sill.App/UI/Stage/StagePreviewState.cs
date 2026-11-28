#nullable enable
using System;
using Sill.Contracts;

namespace Sill.App.UI.Stage;

public sealed record StageLocalOverrides(
    int? ScalePercent = null,
    int? GlassOpacityPercent = null,
    int? MaxIslandWidthDip = null,
    double? DragNormalizedX = null,
    double? DragNormalizedY = null);

public sealed record StagePreviewState(
    IslandDockMode DockMode,
    GlassShape StoredShape,
    GlassShape EffectiveShape,
    VanishStyle EffectiveVanish,
    bool IsLightIsland,
    bool IsLightDesktop,
    bool IsLightTaskbar,
    int ScalePercent,
    int GlassOpacityPercent,
    bool GlassBlurEnabled,
    bool BezelReflectionLine,
    bool ShowCoverArt,
    bool ShowSpectrum,
    AccentMode SpectrumAccent,
    bool TwoLines,
    bool ShowTrackInfoOnly,
    int MaxIslandWidthDip,
    bool KaraokeEnabled,
    bool KaraokeFloat,
    double FloatingNormalizedX,
    double FloatingNormalizedY,
    bool EvadeActive,
    int HoverRestoreDelayMs,
    StageTaskbarEdge TaskbarEdge,
    double TaskbarThicknessDip)
{
    public static StagePreviewState From(
        AppearanceSettings appearance,
        BehaviorSettings behavior,
        EnvironmentSnapshot environment,
        StageLocalOverrides? overrides = null)
    {
        int scale = Math.Clamp(overrides?.ScalePercent ?? appearance.ScalePercent, 85, 160);
        int glassPct = Math.Clamp(
            overrides?.GlassOpacityPercent ?? SillTheme.GlassOpacityPercent(appearance.GlassTintArgb),
            0,
            100);
        int maxWidth = Math.Clamp(overrides?.MaxIslandWidthDip ?? appearance.MaxIslandWidthDip, 320, 720);

        double nx = MiniStageMath.Clamp01(
            overrides?.DragNormalizedX ?? appearance.FloatingNormalizedX ?? AppearanceSettings.DefaultFloatingNormalizedX);
        double ny = MiniStageMath.Clamp01(
            overrides?.DragNormalizedY ?? appearance.FloatingNormalizedY ?? AppearanceSettings.DefaultFloatingNormalizedY);

        bool isLightIsland = SillTheme.IsLight(appearance, environment, ThemeSurface.Island);
        bool isLightDesktop = appearance.Theme == ThemeMode.System
            ? environment.AppsUseLightTheme
            : isLightIsland;
        bool isLightTaskbar = appearance.Theme switch
        {
            ThemeMode.Light => true,
            ThemeMode.Dark => false,
            _ => environment.SystemUsesLightTheme
        };

        (StageTaskbarEdge tbEdge, double tbThick) = MiniStageMath.DetectTaskbarCue(environment.TargetMonitor);

        return new StagePreviewState(
            DockMode: appearance.DockMode,
            StoredShape: appearance.Shape,
            EffectiveShape: MiniStageMath.ResolveEffectiveShape(appearance),
            EffectiveVanish: MiniStageMath.ResolveEffectiveVanish(appearance),
            IsLightIsland: isLightIsland,
            IsLightDesktop: isLightDesktop,
            IsLightTaskbar: isLightTaskbar,
            ScalePercent: scale,
            GlassOpacityPercent: glassPct,
            GlassBlurEnabled: appearance.GlassBlurEnabled && environment.TransparencyEffectsAllowed,
            BezelReflectionLine: appearance.BezelReflectionLine,
            ShowCoverArt: appearance.ShowCoverArt,
            ShowSpectrum: appearance.ShowSpectrum,
            SpectrumAccent: appearance.SpectrumAccent,
            TwoLines: appearance.TwoLines && !appearance.ShowTrackInfoOnly,
            ShowTrackInfoOnly: appearance.ShowTrackInfoOnly,
            MaxIslandWidthDip: maxWidth,
            KaraokeEnabled: appearance.KaraokeEnabled && !appearance.ShowTrackInfoOnly,
            KaraokeFloat: appearance.KaraokeFloat,
            FloatingNormalizedX: nx,
            FloatingNormalizedY: ny,
            EvadeActive: MiniStageMath.IsHoverEvadeActive(appearance, behavior),
            HoverRestoreDelayMs: Math.Clamp(behavior.HoverRestoreDelayMs, 0, 1000),
            TaskbarEdge: tbEdge,
            TaskbarThicknessDip: tbThick);
    }
}
