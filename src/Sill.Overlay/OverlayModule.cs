#nullable enable
using Sill.Contracts;

namespace Sill.Overlay;

public sealed class OverlayModule : IOverlayModule
{
    public IOverlayController CreateOverlayController() => new OverlayController(offscreenHeadlessMode: false);

    /// <summary>
    /// Creates an offscreen (-32000, -32000), zero-focus-steal controller instance for automated
    /// headless DirectComposition + Direct2D1 + Dual-HWND smoke tests.
    /// </summary>
    public IOverlayController CreateHeadlessOverlayController() => new OverlayController(offscreenHeadlessMode: true);
}
