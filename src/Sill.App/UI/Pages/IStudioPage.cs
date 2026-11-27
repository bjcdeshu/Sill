#nullable enable
using System;
using System.Collections.Generic;
using System.Windows;
using Sill.App.Hotkeys;
using Sill.App.Services;
using Sill.Contracts;

namespace Sill.App.UI.Pages;

[Flags]
public enum StudioDirtyFlags
{
    None = 0,
    Settings = 1 << 0,
    Media = 1 << 1,
    Environment = 1 << 2,
    Lyrics = 1 << 3,
    TrackOffset = 1 << 4,
    Suppression = 1 << 5,
    Hotkeys = 1 << 6,
    ImportOutcome = 1 << 7,
    All = Settings | Media | Environment | Lyrics | TrackOffset | Suppression | Hotkeys | ImportOutcome
}

public sealed record StudioSceneSnapshot(
    OverlayScene Scene,
    IReadOnlyList<HotkeyBindingStatus> Hotkeys,
    LyricifyImportOutcome? LastImportOutcome);

public interface IStudioPage : IDisposable
{
    UIElement RootElement { get; }
    void Apply(StudioSceneSnapshot snapshot, StudioDirtyFlags dirty);
    void SetPageActive(bool active);
}
