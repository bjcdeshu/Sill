using Sill.Contracts;
using Sill.Core.Media;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class FoundationSmokeTests
{
    [Fact]
    public void MediaModule_CreatesStubServicesCleanly()
    {
        var module = new MediaModule();
        using var sessions = module.CreateSessionService();
        using var env = module.CreateEnvironmentWatcher();
        using var spectrum = module.CreateSpectrumAnalyzer();

        Assert.NotNull(sessions.Current);
        Assert.NotNull(env.Current);
    }
}
