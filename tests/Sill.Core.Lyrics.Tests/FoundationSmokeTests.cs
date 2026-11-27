using System.Threading;
using System.Threading.Tasks;
using Sill.Core.Lyrics;
using Xunit;

namespace Sill.Core.Lyrics.Tests;

public sealed class FoundationSmokeTests
{
    [Fact]
    public async Task LyricsModule_CreatesStubStoreAndEngine()
    {
        var module = new LyricsModule();
        using var store = module.CreateStateStore(".");
        var state = await store.ReadAsync(CancellationToken.None);
        Assert.Equal(75, state.Settings.Appearance.ScalePercent);
    }
}
