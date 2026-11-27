#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Sill.Contracts;

namespace Sill.Core.Lyrics.Storage;

/// <summary>
/// Thread-safe, crash-atomic <see cref="IUserStateStore"/> persisting <c>settings.json</c>
/// with optimistic concurrency (<c>expectedRevision</c>), lenient enum schema migration,
/// corrupt-file quarantine (<c>settings.corrupt-&lt;timestamp&gt;.json</c>), and <c>.bak</c> recovery.
/// </summary>
public sealed class JsonUserStateStore : IUserStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new LenientEnumJsonConverterFactory() }
    };

    private readonly string _settingsFilePath;
    private readonly string _backupFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UserState? _cachedState;
    private bool _disposed;

    public JsonUserStateStore(string settingsFilePath)
    {
        if (string.IsNullOrWhiteSpace(settingsFilePath))
        {
            throw new ArgumentException("Settings file path must not be empty.", nameof(settingsFilePath));
        }

        _settingsFilePath = Path.GetFullPath(settingsFilePath);
        _backupFilePath = _settingsFilePath + ".bak";
    }

    public string SettingsFilePath => _settingsFilePath;

    public async Task<UserState> ReadAsync(CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            return await ReadLockedAsync(cancel).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> TryCommitAsync(long expectedRevision, UserState nextState, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(nextState);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            UserState current = await ReadLockedAsync(cancel).ConfigureAwait(false);
            if (current.Revision != expectedRevision)
            {
                return false;
            }

            UserState sanitized = SanitizeState(nextState) with
            {
                SchemaVersion = nextState.SchemaVersion > 0 ? nextState.SchemaVersion : 1,
                Revision = expectedRevision + 1
            };

            await WriteAtomicallyLockedAsync(sanitized, cancel).ConfigureAwait(false);
            _cachedState = sanitized;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<UserState> ReadLockedAsync(CancellationToken cancel)
    {
        if (_cachedState is not null)
        {
            return _cachedState;
        }

        (UserState? primary, bool primaryCorrupt) = await TryLoadFromFileAsync(_settingsFilePath, cancel).ConfigureAwait(false);
        if (primary is not null)
        {
            _cachedState = SanitizeState(primary);
            return _cachedState;
        }

        if (primaryCorrupt)
        {
            TryQuarantineCorruptFile(_settingsFilePath);
        }

        (UserState? backup, _) = await TryLoadFromFileAsync(_backupFilePath, cancel).ConfigureAwait(false);
        _cachedState = backup is not null ? SanitizeState(backup) : UserState.CreateDefault();
        return _cachedState;
    }

    private static async Task<(UserState? State, bool WasCorruptJson)> TryLoadFromFileAsync(string path, CancellationToken cancel)
    {
        if (!File.Exists(path))
        {
            return (null, false);
        }

        try
        {
            await using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);

            if (fs.Length == 0)
            {
                return (null, false);
            }

            UserState? parsed = await JsonSerializer.DeserializeAsync<UserState>(fs, JsonOptions, cancel).ConfigureAwait(false);
            return (parsed, parsed is null);
        }
        catch (JsonException)
        {
            return (null, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, false);
        }
    }

    private static void TryQuarantineCorruptFile(string sourcePath)
    {
        try
        {
            if (!File.Exists(sourcePath))
            {
                return;
            }

            string dir = Path.GetDirectoryName(sourcePath) ?? ".";
            string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            string corruptCopyPath = Path.Combine(dir, $"settings.corrupt-{stamp}.json");
            File.Move(sourcePath, corruptCopyPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort quarantine; fallback state loading proceeds regardless.
        }
    }

    private async Task WriteAtomicallyLockedAsync(UserState state, CancellationToken cancel)
    {
        string? dir = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = $"{_settingsFilePath}.{Guid.NewGuid():N}.tmp";
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);

        try
        {
            await using (var fs = new FileStream(
                tmpPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            {
                await fs.WriteAsync(jsonBytes, cancel).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(_settingsFilePath))
            {
                try
                {
                    File.Copy(_settingsFilePath, _backupFilePath, overwrite: true);
                }
                catch (IOException)
                {
                }
            }

            File.Move(tmpPath, _settingsFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private static UserState SanitizeState(UserState state)
    {
        AppSettings defaults = AppSettings.CreateDefault();
        AppSettings rawSettings = state.Settings ?? defaults;

        MediaSettings rawMedia = rawSettings.Media ?? defaults.Media;
        LyricSettings rawLyrics = rawSettings.Lyrics ?? defaults.Lyrics;

        var sanitizedSettings = new AppSettings(
            Appearance: rawSettings.Appearance ?? defaults.Appearance,
            Behavior: rawSettings.Behavior ?? defaults.Behavior,
            Media: rawMedia with
            {
                PriorityAppPatterns = rawMedia.PriorityAppPatterns ?? defaults.Media.PriorityAppPatterns,
                AppRules = rawMedia.AppRules ?? defaults.Media.AppRules
            },
            Lyrics: rawLyrics with
            {
                EnabledProviders = rawLyrics.EnabledProviders ?? defaults.Lyrics.EnabledProviders,
                LocalSearchFolders = rawLyrics.LocalSearchFolders ?? Array.Empty<string>()
            },
            Hotkeys: rawSettings.Hotkeys ?? defaults.Hotkeys);

        IReadOnlyDictionary<string, TrackPreference> overrides = state.TrackOverrides is not null
            ? new Dictionary<string, TrackPreference>(state.TrackOverrides, StringComparer.Ordinal)
            : new Dictionary<string, TrackPreference>(StringComparer.Ordinal);

        IReadOnlyList<string> fingerprints = state.AppliedImportFingerprints is not null
            ? new List<string>(state.AppliedImportFingerprints)
            : Array.Empty<string>();

        return new UserState(
            SchemaVersion: state.SchemaVersion > 0 ? state.SchemaVersion : 1,
            Revision: Math.Max(0, state.Revision),
            Settings: sanitizedSettings,
            TrackOverrides: overrides,
            AppliedImportFingerprints: fingerprints);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Dispose();
    }

    /// <summary>
    /// Lenient JSON enum converter falling back to default enum <c>0</c> on removed/unknown enum names
    /// (such as legacy <c>"MicroFilletIsland"</c>) instead of throwing <see cref="JsonException"/>.
    /// </summary>
    private sealed class LenientEnumJsonConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
        {
            Type converterType = typeof(LenientEnumConverter<>).MakeGenericType(typeToConvert);
            return (JsonConverter)Activator.CreateInstance(converterType)!;
        }

        private sealed class LenientEnumConverter<TEnum> : JsonConverter<TEnum>
            where TEnum : struct, Enum
        {
            private static readonly bool IsFlags = Attribute.IsDefined(typeof(TEnum), typeof(FlagsAttribute));

            public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    string? raw = reader.GetString();
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        return default;
                    }

                    if (Enum.TryParse<TEnum>(raw, ignoreCase: true, out TEnum parsed) &&
                        (IsFlags || Enum.IsDefined(parsed)))
                    {
                        return parsed;
                    }

                    if (IsFlags)
                    {
                        long combined = 0;
                        foreach (string part in raw.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (Enum.TryParse<TEnum>(part, ignoreCase: true, out TEnum flagVal))
                            {
                                combined |= Convert.ToInt64(flagVal, CultureInfo.InvariantCulture);
                            }
                        }

                        return (TEnum)Enum.ToObject(typeof(TEnum), combined);
                    }

                    return default;
                }

                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long numeric))
                {
                    TEnum candidate = (TEnum)Enum.ToObject(typeof(TEnum), numeric);
                    return IsFlags || Enum.IsDefined(candidate) ? candidate : default;
                }

                reader.Skip();
                return default;
            }

            public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
                writer.WriteStringValue(value.ToString());
        }
    }
}
