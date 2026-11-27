#nullable enable
using Sill.Contracts;

namespace Sill.Core.Media;

public sealed class MediaModule : IMediaModule
{
    public IMediaSessionService CreateSessionService() => new GsmtcMediaSessionService();
    public IEnvironmentWatcher CreateEnvironmentWatcher() => new Win32EnvironmentWatcher();
    public ISpectrumAnalyzer CreateSpectrumAnalyzer() => new WasapiSpectrumAnalyzer();
}
