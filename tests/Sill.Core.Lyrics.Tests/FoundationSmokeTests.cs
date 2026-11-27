using System;
using System.IO;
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
        string tempRoot = Path.Combine(Path.GetTempPath(), "Sill_LyricsSmoke_" + Guid.NewGuid().ToString("N"));
        using var store = module.CreateStateStore(tempRoot);
        var state = await store.ReadAsync(CancellationToken.None);
        Assert.Equal(100, state.Settings.Appearance.ScalePercent);
    }
}
