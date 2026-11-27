using Sill.Contracts;
using Sill.Overlay;
using Xunit;

namespace Sill.Overlay.Tests;

public sealed class FoundationSmokeTests
{
    [Fact]
    public void GlassShape_ContainsOnlyFlushBottomTabAndMicroGapPill()
    {
        var values = System.Enum.GetNames<GlassShape>();
        Assert.Equal(new[] { nameof(GlassShape.FlushBottomTab), nameof(GlassShape.MicroGapPill) }, values);
    }

    [Fact]
    public void HostBackdropAndVorticeDirect2D1_InitializeCleanlyOnHost()
    {
        var report = CompositionBackdropSmokeProbe.VerifyHostCapabilities();
        Assert.True(report.Success, report.ErrorMessage ?? "Smoke probe failed.");
        Assert.True(report.D3D11AndD2D1Created);
        Assert.True(report.HostBackdropBrushCreated);
        Assert.True(report.DesktopWindowTargetBound);
        Assert.True(report.ZeroLatencyExStylesVerified);
    }
}
