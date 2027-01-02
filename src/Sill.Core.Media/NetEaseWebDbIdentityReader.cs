using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sill.Contracts;

namespace Sill.Core.Media;

// Only these fields can outlive parsing a history row or a playback event.
internal sealed record NetEaseRecording(string SongId, string Title, string[] Artists, string Album, long? DurationMs)
{
    internal static bool ValidId(string? id) =>
        id is { Length: > 0 and <= 20 } && id.All(char.IsAsciiDigit) && id.Any(c => c != '0');

    internal static string? Field(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    internal static NetEaseRecording? Parse(JsonElement obj, string? rowId = null)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (obj.TryGetProperty("track", out var track) && track.ValueKind == JsonValueKind.Object) obj = track;
        string? id = Field(obj, "id") ?? Field(obj, "trackId") ?? rowId;
        if (!ValidId(id) || (rowId != null && rowId != id)) return null;
        var names = new List<string>();
        if ((obj.TryGetProperty("artists", out var artists) || obj.TryGetProperty("ar", out artists)) &&
            artists.ValueKind == JsonValueKind.Array)
        {
            foreach (var artist in artists.EnumerateArray())
            {
                string? name = artist.ValueKind == JsonValueKind.String ? artist.GetString() : Field(artist, "name");
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }
        }
        if (!obj.TryGetProperty("album", out var album)) obj.TryGetProperty("al", out album);
        string? albumName = album.ValueKind == JsonValueKind.String ? album.GetString() :
            Field(album, "name") ?? Field(album, "albumName");
        long.TryParse(Field(obj, "duration") ?? Field(obj, "dt"), NumberStyles.None, CultureInfo.InvariantCulture, out long duration);
        return new(id!, Field(obj, "name") ?? "", names.ToArray(), albumName ?? "", duration > 0 ? duration : null);
    }

    internal bool Matches(TrackMetadata track, bool requireBoth = true)
    {
        static string Normalize(string value) =>
            string.Concat(value.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();

        string title = Normalize(Title);
        if (title.Length == 0 ? requireBoth : title != Normalize(track.Title)) return false;
        if (Artists.Length == 0 || track.Artists.Count == 0) return !requireBoth;
        var artists = Artists.Select(Normalize).Where(a => a.Length > 0).ToArray();
        return artists.Intersect(track.Artists.Select(Normalize)).Any() ||
            (artists.Length > 0 && string.Concat(artists) == Normalize(track.PrimaryArtist));
    }
}

internal sealed class NetEaseWebDbIdentityReader(string? path = null)
{
    private readonly string _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NetEase", "CloudMusic", "Library", "webdb.dat");
    private (DateTime Mtime, long Size, DateTime WalMtime, long WalSize)? _stamp;
    private List<NetEaseRecording> _cache = [];
    private long _nextCheck;

    internal NetEaseRecording? Find(TrackMetadata track, string? expectedId = null)
    {
        if (Stopwatch.GetTimestamp() >= _nextCheck)
        {
            _nextCheck = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            try
            {
                var db = new FileInfo(_path);
                var wal = new FileInfo(_path + "-wal");
                var stamp = (db.LastWriteTimeUtc, db.Length, wal.LastWriteTimeUtc, wal.Exists ? wal.Length : 0);
                if (_stamp != stamp)
                {
                    _cache = ReadRows();
                    _stamp = stamp;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException)
            {
                _stamp = null;
                _cache.Clear();
            }
        }
        return _cache.FirstOrDefault(row => (expectedId == null || row.SongId == expectedId) && row.Matches(track));
    }

    private List<NetEaseRecording> ReadRows()
    {
        var rows = new List<NetEaseRecording>(6);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT playtime, id, jsonStr FROM historyTracks ORDER BY playtime DESC LIMIT 6";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(1) || reader.IsDBNull(2)) continue;
            try
            {
                using var json = JsonDocument.Parse(reader.GetString(2));
                if (NetEaseRecording.Parse(json.RootElement, reader.GetString(1)) is { } row) rows.Add(row);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                // Incomplete history rows must not hide a valid earlier match.
            }
        }
        return rows;
    }
}
