#nullable enable
using System;
using System.IO;
using Sill.Contracts;
using Sill.Core.Lyrics.Import;
using Sill.Core.Lyrics.Storage;

namespace Sill.Core.Lyrics;

/// <summary>
/// Composition root factory for <c>Sill.Core.Lyrics</c>.
/// </summary>
public sealed class LyricsModule : ILyricsModule
{
    public ILyricsEngine CreateLyricsEngine(string dataRoot) =>
        new LyricsEngine(dataRoot);

    public IUserStateStore CreateStateStore(string dataRoot)
    {
        string resolvedRoot = string.IsNullOrWhiteSpace(dataRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Sill")
            : Path.GetFullPath(dataRoot);

        return new JsonUserStateStore(Path.Combine(resolvedRoot, "settings.json"));
    }

    public IHabitImporter CreateHabitImporter() =>
        new LyricifyHabitImporter();
}
