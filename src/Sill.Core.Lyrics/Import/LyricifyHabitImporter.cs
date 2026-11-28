#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Sill.Contracts;
using Sill.Core.Lyrics.Normalization;

namespace Sill.Core.Lyrics.Import;

/// <summary>
/// Strictly read-only discovery and temp-copy habit importer for Microsoft Store Lyricify Fusion
/// (<c>63265WXRIW.193470E81A0DE_*</c>) and standalone Lyricify Lite configurations.
/// Never mutates or locks files in the source application directory.
/// </summary>
public sealed class LyricifyHabitImporter : IHabitImporter
{
    private const string StorePackagePrefix = "63265WXRIW.193470E81A0DE_";

    public Task<IReadOnlyList<ImportCandidateSource>> DiscoverAsync(string? customFolder, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var discovered = new List<ImportCandidateSource>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(customFolder))
        {
            ProbeCustomRoot(customFolder.Trim(), discovered, seenRoots);
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            string packagesDir = Path.Combine(localAppData, "Packages");
            if (Directory.Exists(packagesDir))
            {
                try
                {
                    foreach (string pkgDir in Directory.EnumerateDirectories(packagesDir, StorePackagePrefix + "*"))
                    {
                        string roamingLite = Path.Combine(pkgDir, "LocalCache", "Roaming", "Lyricify", "Lyricify Lite");
                        TryAddCandidateDirectory(roamingLite, "Lyricify Fusion (Microsoft Store)", discovered, seenRoots);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            TryAddCandidateDirectory(
                Path.Combine(localAppData, "Lyricify", "Lyricify Lite"),
                "Lyricify Lite (LocalAppData)",
                discovered,
                seenRoots);
        }

        string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(roamingAppData))
        {
            TryAddCandidateDirectory(
                Path.Combine(roamingAppData, "Lyricify", "Lyricify Lite"),
                "Lyricify Lite (AppData)",
                discovered,
                seenRoots);
        }

        return Task.FromResult<IReadOnlyList<ImportCandidateSource>>(discovered);
    }

    public async Task<ImportPreview> BuildPreviewAsync(
        ImportCandidateSource source,
        UserState baseline,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(baseline);
        cancel.ThrowIfCancellationRequested();

        var mapped = new List<string>();
        var skipped = new List<string>();
        var warnings = new List<string>();

        if (!File.Exists(source.SettingsJsonPath))
        {
            warnings.Add($"Settings file not found: {source.SettingsJsonPath}");
            return new ImportPreview(
                Fingerprint: "missing",
                BasedOnRevision: baseline.Revision,
                ProposedState: baseline,
                MappedItems: mapped,
                SkippedItems: skipped,
                Warnings: warnings);
        }

        string tempStagingDir = Path.Combine(Path.GetTempPath(), $"Sill_LyricifyImport_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStagingDir);

        try
        {
            string tempSettingsPath = Path.Combine(tempStagingDir, "Settings.json");
            await CopyFileReadOnlyAsync(source.SettingsJsonPath, tempSettingsPath, cancel).ConfigureAwait(false);

            string? tempHotKeyPath = null;
            if (!string.IsNullOrWhiteSpace(source.HotKeyJsonPath) && File.Exists(source.HotKeyJsonPath))
            {
                tempHotKeyPath = Path.Combine(tempStagingDir, "HotKey.json");
                await CopyFileReadOnlyAsync(source.HotKeyJsonPath, tempHotKeyPath, cancel).ConfigureAwait(false);
            }

            string? tempCatalogDbPath = null;
            bool catalogExpected = !string.IsNullOrWhiteSpace(source.CatalogDbPath) && File.Exists(source.CatalogDbPath);
            if (catalogExpected)
            {
                string candidateCatalogPath = Path.Combine(tempStagingDir, "LyricsCatalog.db");
                if (TryBackupCatalogDatabaseReadOnly(source.CatalogDbPath!, candidateCatalogPath, warnings))
                {
                    tempCatalogDbPath = candidateCatalogPath;
                }
            }

            string fingerprint = await ComputeFingerprintAsync(tempSettingsPath, tempHotKeyPath, source.CatalogDbPath, cancel)
                .ConfigureAwait(false);

            if (baseline.AppliedImportFingerprints.Contains(fingerprint, StringComparer.OrdinalIgnoreCase))
            {
                warnings.Add("This Lyricify Fusion configuration snapshot has already been imported.");
            }

            AppSettings currentSettings = baseline.Settings;
            AppearanceSettings appearance = currentSettings.Appearance;
            if ((baseline.SchemaVersion < UserState.CurrentSchemaVersion || baseline.Revision == 0) &&
                appearance.GlassTintArgb == AppearanceSettings.LegacyDefaultGlassTintArgb)
            {
                appearance = appearance with { GlassTintArgb = AppearanceSettings.DefaultGlassTintArgb };
            }
            BehaviorSettings behavior = currentSettings.Behavior;
            MediaSettings media = currentSettings.Media;
            LyricSettings lyrics = currentSettings.Lyrics;
            var hotkeys = new List<HotkeyBinding>(currentSettings.Hotkeys);
            var trackOverrides = new Dictionary<string, TrackPreference>(baseline.TrackOverrides, StringComparer.Ordinal);

            // 1. Parse Settings.json from read-only temp copy
            byte[] settingsBytes = await File.ReadAllBytesAsync(tempSettingsPath, cancel).ConfigureAwait(false);
            using (var settingsDoc = JsonDocument.Parse(settingsBytes))
            {
                JsonElement root = settingsDoc.RootElement;

                if (TryGetBool(root, "prefer_simplified_chinese", out bool preferSimp))
                {
                    lyrics = lyrics with { PreferSimplifiedChinese = preferSimp };
                    mapped.Add($"lyrics.PreferSimplifiedChinese = {preferSimp}");
                }

                if (TryGetBool(root, "hotkey_notification", out bool hotkeyToast))
                {
                    behavior = behavior with { SilentHotkeys = !hotkeyToast };
                    mapped.Add($"behavior.SilentHotkeys = {!hotkeyToast}");
                }

                if (TryGetInt(root, "device_latency", out int latencyMs))
                {
                    lyrics = lyrics with { GlobalOffsetMs = Math.Clamp(latencyMs, -10_000, 10_000) };
                    mapped.Add($"lyrics.GlobalOffsetMs = {lyrics.GlobalOffsetMs}ms");
                }

                if (root.TryGetProperty("dynamic_lyrics_island", out JsonElement island) &&
                    island.ValueKind == JsonValueKind.Object)
                {
                    ApplyIslandSettings(island, ref appearance, ref behavior, mapped, skipped);
                }

                if (root.TryGetProperty("lyrics", out JsonElement lyricsNode) &&
                    lyricsNode.ValueKind == JsonValueKind.Object)
                {
                    ApplyLyricsSettings(lyricsNode, ref lyrics, mapped, skipped);
                }

                if (root.TryGetProperty("sessions", out JsonElement sessionsNode) &&
                    sessionsNode.ValueKind == JsonValueKind.Array)
                {
                    ApplySessionRules(sessionsNode, ref media, mapped);
                }
            }

            // 2. Parse HotKey.json from read-only temp copy
            if (tempHotKeyPath is not null)
            {
                byte[] hotKeyBytes = await File.ReadAllBytesAsync(tempHotKeyPath, cancel).ConfigureAwait(false);
                ApplyHotKeyJson(hotKeyBytes, hotkeys, mapped, skipped, warnings);
            }

            // 3. Inspect LyricsCatalog.db from read-only temp copy
            bool catalogCompleted = !catalogExpected;
            if (tempCatalogDbPath is not null)
            {
                catalogCompleted = InspectCatalogDatabaseReadOnly(tempCatalogDbPath, trackOverrides, mapped, warnings);
            }

            var updatedFingerprints = new List<string>(baseline.AppliedImportFingerprints);
            if (catalogCompleted)
            {
                if (!updatedFingerprints.Contains(fingerprint, StringComparer.OrdinalIgnoreCase))
                {
                    updatedFingerprints.Add(fingerprint);
                }
            }
            else
            {
                warnings.Add("[CATALOG_INCOMPLETE] LyricsCatalog.db could not be snapshotted cleanly; catalog import remains retryable.");
                fingerprint = string.Empty;
            }

            var proposedSettings = new AppSettings(
                Appearance: appearance,
                Behavior: behavior,
                Media: media,
                Lyrics: lyrics,
                Hotkeys: hotkeys);

            var proposedState = new UserState(
                SchemaVersion: Math.Max(baseline.SchemaVersion, UserState.CurrentSchemaVersion),
                Revision: baseline.Revision,
                Settings: proposedSettings,
                TrackOverrides: trackOverrides,
                AppliedImportFingerprints: updatedFingerprints);

            return new ImportPreview(
                Fingerprint: fingerprint,
                BasedOnRevision: baseline.Revision,
                ProposedState: proposedState,
                MappedItems: mapped,
                SkippedItems: skipped,
                Warnings: warnings);
        }
        finally
        {
            TryDeleteTempDirectory(tempStagingDir);
        }
    }

    private static void ApplyIslandSettings(
        JsonElement island,
        ref AppearanceSettings appearance,
        ref BehaviorSettings behavior,
        List<string> mapped,
        List<string> skipped)
    {
        if (TryGetDouble(island, "scale", out double scale) && scale > 0.1)
        {
            // Lyricify's 0.75 island scale corresponds visually to Sill's 100% standard scale.
            int scalePct = Math.Clamp((int)Math.Round(scale / 0.75 * 100.0), 90, 160);
            appearance = appearance with { ScalePercent = scalePct };
            mapped.Add($"appearance.ScalePercent = {scalePct}%");
        }

        if (TryGetBool(island, "duo_line", out bool duoLine))
        {
            appearance = appearance with { TwoLines = duoLine };
            mapped.Add($"appearance.TwoLines = {duoLine}");
        }

        if (TryGetBool(island, "hide_translation", out bool hideTrans))
        {
            appearance = appearance with
            {
                HideTranslation = hideTrans,
                HideRomanization = hideTrans,
                Secondary = hideTrans ? SecondLineMode.None : SecondLineMode.Translation
            };
            mapped.Add($"appearance.HideTranslation = {hideTrans}");
        }

        if (TryGetBool(island, "is_show_track_info_only", out bool trackOnly))
        {
            appearance = appearance with { ShowTrackInfoOnly = trackOnly };
            mapped.Add($"appearance.ShowTrackInfoOnly = {trackOnly}");
        }

        if (island.TryGetProperty("font_family", out JsonElement fontEl) && fontEl.ValueKind == JsonValueKind.String)
        {
            string font = fontEl.GetString() ?? string.Empty;
            appearance = appearance with { FontFamily = font };
            mapped.Add($"appearance.FontFamily = \"{font}\"");
        }

        if (TryGetBool(island, "bold_text", out bool bold))
        {
            int weight = bold ? 600 : 400;
            appearance = appearance with { FontWeight = weight };
            mapped.Add($"appearance.FontWeight = {weight}");
        }

        if (TryGetDouble(island, "background_opacity", out double bgOpacity) && bgOpacity >= 0.0 && bgOpacity <= 1.0)
        {
            uint alpha = (uint)Math.Clamp((int)Math.Round(bgOpacity * 255.0), 0, 255);
            uint rgb = appearance.GlassTintArgb & 0x00FF_FFFFu;
            uint nextTint = (alpha << 24) | rgb;
            appearance = appearance with { GlassTintArgb = nextTint };
            mapped.Add($"appearance.GlassTintArgb = 0x{nextTint:X8} (opacity {bgOpacity:0.00})");
        }

        if (TryGetBool(island, "is_karaoke", out bool isKaraoke))
        {
            appearance = appearance with { KaraokeEnabled = isKaraoke };
            mapped.Add($"appearance.KaraokeEnabled = {isKaraoke}");
        }

        if (TryGetBool(island, "karaoke_style_float", out bool kFloat))
        {
            appearance = appearance with { KaraokeFloat = kFloat };
            mapped.Add($"appearance.KaraokeFloat = {kFloat}");
        }

        if (TryGetDouble(island, "karaoke_style_float_height", out double floatDip) && !double.IsNaN(floatDip))
        {
            appearance = appearance with { KaraokeFloatDip = Math.Clamp(floatDip, -4.0, 4.0) };
        }

        if (TryGetBool(island, "karaoke_style_word_shine", out bool shine))
        {
            appearance = appearance with { KaraokeWordShine = shine };
            mapped.Add($"appearance.KaraokeWordShine = {shine}");
        }

        if (TryGetBool(island, "karaoke_chinese_easing", out bool cjkEase))
        {
            appearance = appearance with { KaraokeChineseEasing = cjkEase };
            mapped.Add($"appearance.KaraokeChineseEasing = {cjkEase}");
        }

        if (TryGetInt(island, "left_content", out int leftContent))
        {
            bool showCover = leftContent == 1;
            if (TryGetBool(island, "show_artist_image", out bool showArtistImg))
            {
                showCover = showCover && showArtistImg;
            }

            appearance = appearance with { ShowCoverArt = showCover };
            mapped.Add($"appearance.ShowCoverArt = {showCover}");
        }

        if (TryGetInt(island, "right_content", out int rightContent))
        {
            bool showSpec = rightContent == 2;
            appearance = appearance with { ShowSpectrum = showSpec };
            mapped.Add($"appearance.ShowSpectrum = {showSpec}");
        }

        if (TryGetBool(island, "auto_hide", out bool autoHide))
        {
            behavior = behavior with
            {
                OnPause = autoHide ? PauseMode.HideAfterDelay : PauseMode.KeepVisible
            };
            mapped.Add($"behavior.OnPause = {behavior.OnPause}");
        }

        bool fsHide = (TryGetBool(island, "fullscreen_hide", out bool fh1) && fh1) ||
                      (TryGetBool(island, "fullscreen_lyrics_auto_hide", out bool fh2) && fh2);
        behavior = behavior with { HideInFullscreen = fsHide };
        mapped.Add($"behavior.HideInFullscreen = {fsHide}");

        if (island.TryGetProperty("byland_mode", out _))
        {
            skipped.Add("dynamic_lyrics_island.byland_mode (upgraded from top-edge opaque notch to bottom FlushBottomTab Liquid Glass with HoverHide=true)");
        }
    }

    private static void ApplyLyricsSettings(
        JsonElement lyricsNode,
        ref LyricSettings lyrics,
        List<string> mapped,
        List<string> skipped)
    {
        if (lyricsNode.TryGetProperty("search_policy", out JsonElement policy) &&
            policy.ValueKind == JsonValueKind.Object &&
            TryGetBool(policy, "prefer_word_synced_lyrics", out bool preferWord))
        {
            lyrics = lyrics with { PreferWordSynced = preferWord };
            mapped.Add($"lyrics.PreferWordSynced = {preferWord}");
        }

        if (lyricsNode.TryGetProperty("lyrics_sources", out JsonElement sources) &&
            sources.ValueKind == JsonValueKind.Object)
        {
            // Preserve Sill's canonical fast-race priority while honoring user enable/disable toggles.
            var canonicalMap = new (string JsonKey, LyricProvider Provider)[]
            {
                ("netease_music", LyricProvider.NetEase),
                ("qq_music", LyricProvider.QQMusic),
                ("kugou_music", LyricProvider.Kugou),
                ("lrclib", LyricProvider.LRCLIB)
            };

            var enabled = new List<LyricProvider>();
            foreach ((string key, LyricProvider provider) in canonicalMap)
            {
                if (sources.TryGetProperty(key, out JsonElement pNode) && pNode.ValueKind == JsonValueKind.Object)
                {
                    if (!TryGetBool(pNode, "is_enabled", out bool isEnabled) || isEnabled)
                    {
                        enabled.Add(provider);
                    }
                }
                else
                {
                    enabled.Add(provider);
                }
            }

            if (enabled.Count > 0)
            {
                lyrics = lyrics with { EnabledProviders = enabled };
                mapped.Add($"lyrics.EnabledProviders = [{string.Join(", ", enabled)}]");
            }

            foreach (string unsupported in new[] { "soda_music", "apple_music", "spotify", "musixmatch" })
            {
                if (sources.TryGetProperty(unsupported, out JsonElement uNode) &&
                    uNode.ValueKind == JsonValueKind.Object &&
                    TryGetBool(uNode, "is_enabled", out bool uEnabled) && uEnabled)
                {
                    skipped.Add($"lyrics_sources.{unsupported} (clean-room build uses open NetEase/QQMusic/Kugou/LRCLIB engines)");
                }
            }
        }
    }

    private static void ApplySessionRules(
        JsonElement sessionsArray,
        ref MediaSettings media,
        List<string> mapped)
    {
        var rules = new List<PlayerRule>(media.AppRules);
        foreach (JsonElement item in sessionsArray.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("id", out JsonElement idEl) ||
                idEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string appId = (idEl.GetString() ?? string.Empty).Trim();
            if (appId.Length == 0)
            {
                continue;
            }

            bool? sessionEnabled = TryGetNullableBool(item, "is_enabled");
            bool? lyricsEnabled = TryGetNullableBool(item, "is_lyrics_enabled");

            if (sessionEnabled == false || lyricsEnabled == false)
            {
                string pattern = appId.Contains('*') ? appId : $"*{appId}*";
                bool alreadyCovered = rules.Any(r =>
                    r.SessionRule == RuleAction.Deny &&
                    r.AppPattern.Contains(appId, StringComparison.OrdinalIgnoreCase));

                if (!alreadyCovered)
                {
                    rules.Add(new PlayerRule(pattern, RuleAction.Deny, RuleAction.Deny));
                }

                mapped.Add($"media.AppRules Deny \"{appId}\"");
            }
            else if (sessionEnabled == true)
            {
                bool alreadyCovered = rules.Any(r =>
                    r.AppPattern.Equals(appId, StringComparison.OrdinalIgnoreCase));
                if (!alreadyCovered)
                {
                    rules.Add(new PlayerRule(appId, RuleAction.Allow, RuleAction.Allow));
                    mapped.Add($"media.AppRules Allow \"{appId}\"");
                }
            }
        }

        media = media with { AppRules = rules };
    }

    private static void ApplyHotKeyJson(
        byte[] hotKeyBytes,
        List<HotkeyBinding> hotkeys,
        List<string> mapped,
        List<string> skipped,
        List<string> warnings)
    {
        try
        {
            using var doc = JsonDocument.Parse(hotKeyBytes);
            if (!doc.RootElement.TryGetProperty("hotkeys", out JsonElement arr) ||
                arr.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("name", out JsonElement nameEl) ||
                    nameEl.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("keyGesture", out JsonElement gestureEl) ||
                    gestureEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string name = nameEl.GetString() ?? string.Empty;
                AppCommandKind? command = name switch
                {
                    "DynamicLyricsIsland" => AppCommandKind.ToggleVisible,
                    "RefreshLyrics" => AppCommandKind.RefreshLyrics,
                    _ => null
                };

                if (!command.HasValue)
                {
                    skipped.Add($"hotkey.{name} (legacy non-island view)");
                    continue;
                }

                if (!TryGetInt(gestureEl, "Key", out int wpfKey) ||
                    !TryGetInt(gestureEl, "Modifiers", out int rawMods))
                {
                    continue;
                }

                int vk = ConvertWpfKeyToVirtualKey(wpfKey);
                if (vk <= 0)
                {
                    warnings.Add($"Unrecognized WPF Key code {wpfKey} for hotkey {name}.");
                    continue;
                }

                var mods = (HotModifiers)(rawMods & 0x0F);
                hotkeys.RemoveAll(h => h.Command == command.Value);
                hotkeys.Add(new HotkeyBinding(command.Value, mods, vk));
                mapped.Add($"hotkey.{command.Value} = {mods} + 0x{vk:X2}");
            }
        }
        catch (JsonException ex)
        {
            warnings.Add($"HotKey.json parse warning: {ex.Message}");
        }
    }

    private static bool InspectCatalogDatabaseReadOnly(
        string tempDbPath,
        Dictionary<string, TrackPreference> trackOverrides,
        List<string> mapped,
        List<string> warnings)
    {
        try
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = tempDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            };

            using var conn = new SqliteConnection(csb.ToString());
            conn.Open();

            long trackCount = 0;
            long assetCount = 0;

            using (SqliteCommand countCmd = conn.CreateCommand())
            {
                countCmd.CommandText = "SELECT COUNT(*) FROM catalog_tracks;";
                trackCount = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            using (SqliteCommand assetCmd = conn.CreateCommand())
            {
                assetCmd.CommandText = "SELECT COUNT(*) FROM lyrics_assets;";
                assetCount = Convert.ToInt64(assetCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            int importedSelections = 0;
            using (SqliteCommand selCmd = conn.CreateCommand())
            {
                selCmd.CommandText = """
                    SELECT t.title, t.artist, t.duration_ms, a.provider, a.payload_json
                    FROM catalog_tracks t
                    INNER JOIN lyrics_assets a ON a.id = t.selected_asset_id
                    WHERE t.selected_asset_id IS NOT NULL;
                    """;

                using SqliteDataReader reader = selCmd.ExecuteReader();
                while (reader.Read())
                {
                    string title = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    string artist = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    long? durMs = reader.IsDBNull(2) ? null : reader.GetInt64(2);
                    string? providerRaw = reader.IsDBNull(3) ? null : reader.GetString(3);
                    string? payloadJson = reader.IsDBNull(4) ? null : reader.GetString(4);

                    if (TryMapCatalogProviderSelection(providerRaw, payloadJson, out SourceRef? boundSource) &&
                        boundSource is not null &&
                        !string.IsNullOrWhiteSpace(title))
                    {
                        string canonicalKey = BuildCanonicalGsmtcTrackKey(title, artist);
                        if (canonicalKey.Length > 0)
                        {
                            IReadOnlyList<string> splitArtists = SplitGsmtcArtists(artist);
                            string storageKey = durMs is > 0
                                ? Matching.TrackMatcher.BuildNormalizedTrackLookupKey(
                                    new TrackMetadata(new TrackKey(canonicalKey), title.Trim(), splitArtists, string.Empty, durMs))
                                : canonicalKey;

                            TrackPreference existing = trackOverrides.TryGetValue(storageKey, out TrackPreference? found)
                                ? found
                                : (trackOverrides.TryGetValue(canonicalKey, out TrackPreference? fallbackFound)
                                    ? fallbackFound
                                    : new TrackPreference(null, 0));
                            trackOverrides[storageKey] = existing with { ManualBinding = boundSource };
                            importedSelections++;
                        }
                    }
                }
            }

            mapped.Add($"catalog.Inspected = {trackCount} tracks, {assetCount} cached assets, {importedSelections} manual bindings");
            conn.Close();
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            warnings.Add($"LyricsCatalog.db inspection warning: {ex.Message}");
            return false;
        }
    }

    private static bool TryMapCatalogProviderSelection(
        string? providerName,
        string? payloadJson,
        out SourceRef? sourceRef)
    {
        sourceRef = null;
        if (string.IsNullOrWhiteSpace(providerName) || string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        LyricProvider? provider = providerName.Trim() switch
        {
            var s when s.Equals("NeteaseMusic", StringComparison.OrdinalIgnoreCase) => LyricProvider.NetEase,
            var s when s.Equals("QQMusic", StringComparison.OrdinalIgnoreCase) => LyricProvider.QQMusic,
            var s when s.Equals("KugouMusic", StringComparison.OrdinalIgnoreCase) => LyricProvider.Kugou,
            var s when s.Equals("LRCLIB", StringComparison.OrdinalIgnoreCase) => LyricProvider.LRCLIB,
            _ => null
        };

        if (!provider.HasValue)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.TryGetProperty("providerTrack", out JsonElement pt) &&
                pt.ValueKind == JsonValueKind.Object)
            {
                string id = pt.TryGetProperty("Identifier", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                    ? (idEl.GetString() ?? string.Empty)
                    : string.Empty;
                string secId = pt.TryGetProperty("SecondaryIdentifier", out JsonElement secEl) && secEl.ValueKind == JsonValueKind.String
                    ? (secEl.GetString() ?? string.Empty)
                    : string.Empty;

                if (id.Length > 0)
                {
                    string combined = !string.IsNullOrEmpty(secId) ? $"{id}:{secId}" : id;
                    sourceRef = new SourceRef(provider.Value, combined);
                    return true;
                }
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    /// <summary>
    /// Converts WPF <c>System.Windows.Input.Key</c> integer codes to Win32 <c>VK_*</c> virtual key codes.
    /// </summary>
    internal static int ConvertWpfKeyToVirtualKey(int wpfKey)
    {
        return wpfKey switch
        {
            >= 44 and <= 69 => (wpfKey - 44) + 0x41, // Key.A (44) .. Key.Z (69) -> VK_A (0x41) .. VK_Z (0x5A)
            >= 34 and <= 43 => (wpfKey - 34) + 0x30, // Key.D0 (34) .. Key.D9 (43) -> '0'..'9'
            >= 74 and <= 83 => (wpfKey - 74) + 0x60, // NumPad0..NumPad9 -> VK_NUMPAD0..9
            >= 90 and <= 113 => (wpfKey - 90) + 0x70, // Key.F1 (90) .. Key.F24 (113) -> VK_F1..VK_F24
            18 => 0x20, // Space
            13 => 0x1B, // Escape
            6 => 0x0D,  // Return
            2 => 0x08,  // Back
            3 => 0x09,  // Tab
            23 => 0x25, // Left
            24 => 0x26, // Up
            25 => 0x27, // Right
            26 => 0x28, // Down
            _ => 0
        };
    }

    private static void ProbeCustomRoot(
        string customPath,
        List<ImportCandidateSource> discovered,
        HashSet<string> seenRoots)
    {
        if (!Directory.Exists(customPath))
        {
            return;
        }

        TryAddCandidateDirectory(customPath, "Lyricify (Custom Folder)", discovered, seenRoots);
        TryAddCandidateDirectory(
            Path.Combine(customPath, "LocalCache", "Roaming", "Lyricify", "Lyricify Lite"),
            "Lyricify Fusion (Custom Package Root)",
            discovered,
            seenRoots);

        try
        {
            foreach (string child in Directory.EnumerateDirectories(customPath, StorePackagePrefix + "*"))
            {
                TryAddCandidateDirectory(
                    Path.Combine(child, "LocalCache", "Roaming", "Lyricify", "Lyricify Lite"),
                    "Lyricify Fusion (Microsoft Store)",
                    discovered,
                    seenRoots);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryAddCandidateDirectory(
        string candidateDir,
        string baseLabel,
        List<ImportCandidateSource> discovered,
        HashSet<string> seenRoots)
    {
        if (!Directory.Exists(candidateDir))
        {
            return;
        }

        string fullRoot = Path.GetFullPath(candidateDir);
        if (!seenRoots.Add(fullRoot))
        {
            return;
        }

        string settingsPath = Path.Combine(fullRoot, "Settings.json");
        if (!File.Exists(settingsPath))
        {
            string altSettings = Path.Combine(fullRoot, "Setting.json");
            if (!File.Exists(altSettings))
            {
                return;
            }

            settingsPath = altSettings;
        }

        string hotKeyPath = Path.Combine(fullRoot, "HotKey.json");
        string catalogPath = Path.Combine(fullRoot, "LyricsCatalog.db");
        string versionLabel = TryReadVersionSuffix(Path.Combine(fullRoot, "VersionInfo.json"));

        discovered.Add(new ImportCandidateSource(
            RootFolder: fullRoot,
            SettingsJsonPath: settingsPath,
            HotKeyJsonPath: File.Exists(hotKeyPath) ? hotKeyPath : null,
            CatalogDbPath: File.Exists(catalogPath) ? catalogPath : null,
            DisplayLabel: string.IsNullOrEmpty(versionLabel) ? baseLabel : $"{baseLabel} {versionLabel}"));
    }

    private static string TryReadVersionSuffix(string versionJsonPath)
    {
        if (!File.Exists(versionJsonPath))
        {
            return string.Empty;
        }

        try
        {
            using var fs = new FileStream(versionJsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            foreach (string propName in new[] { "version", "Version", "release_version" })
            {
                if (doc.RootElement.TryGetProperty(propName, out JsonElement v) && v.ValueKind == JsonValueKind.String)
                {
                    return $"v{v.GetString()}";
                }
            }
        }
        catch (Exception)
        {
        }

        return string.Empty;
    }

    private static bool TryBackupCatalogDatabaseReadOnly(
        string sourceDbPath,
        string stagingDbPath,
        List<string> warnings)
    {
        try
        {
            var srcCsb = new SqliteConnectionStringBuilder
            {
                DataSource = sourceDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 2
            };
            var dstCsb = new SqliteConnectionStringBuilder
            {
                DataSource = stagingDbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            };

            using var sourceConnection = new SqliteConnection(srcCsb.ToString());
            using var stagingConnection = new SqliteConnection(dstCsb.ToString());
            sourceConnection.Open();
            stagingConnection.Open();
            sourceConnection.BackupDatabase(stagingConnection);
            stagingConnection.Close();
            sourceConnection.Close();
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            warnings.Add($"LyricsCatalog.db backup warning: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Formats imported track override keys to match <c>GsmtcMediaSessionService</c>'s canonical
    /// <c>{title}|{artist}</c> <see cref="TrackKey"/> format while folding Traditional/Simplified CJK via <c>LCMapStringEx</c>.
    /// </summary>
    internal static string BuildCanonicalGsmtcTrackKey(string? title, string? rawArtist)
    {
        string normTitle = FoldAndCollapseWhitespace(title);
        if (normTitle.Length == 0)
        {
            return string.Empty;
        }

        IReadOnlyList<string> splitArtists = SplitGsmtcArtists(rawArtist);
        string joinedArtist = splitArtists.Count > 0 ? string.Join("/", splitArtists) : string.Empty;
        string normArtist = FoldAndCollapseWhitespace(joinedArtist);
        return $"{normTitle}|{normArtist}";
    }

    private static IReadOnlyList<string> SplitGsmtcArtists(string? rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist))
        {
            return Array.Empty<string>();
        }

        string trimmed = rawArtist.Trim();
        foreach (string sep in new[] { " / ", "、", "; ", "；" })
        {
            if (trimmed.Contains(sep, StringComparison.Ordinal))
            {
                string[] parts = trimmed.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length > 1)
                {
                    return parts;
                }
            }
        }

        if (trimmed.Contains('/', StringComparison.Ordinal) &&
            !trimmed.Equals("AC/DC", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Equals("99/100", StringComparison.OrdinalIgnoreCase))
        {
            string[] slashParts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (slashParts.Length > 1)
            {
                return slashParts;
            }
        }

        return new[] { trimmed };
    }

    private static string FoldAndCollapseWhitespace(string? value)
    {
        string folded = ChineseTextConverter.FoldForMatch(value);
        if (folded.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(folded.Length);
        bool prevSpace = false;
        foreach (char c in folded)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }

        return sb.ToString().Trim();
    }

    private static async Task CopyFileReadOnlyAsync(string sourcePath, string destinationPath, CancellationToken cancel)
    {
        await using var src = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16384,
            useAsync: true);

        await using var dst = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 16384,
            useAsync: true);

        await src.CopyToAsync(dst, 16384, cancel).ConfigureAwait(false);
    }

    private static async Task<string> ComputeFingerprintAsync(
        string settingsPath,
        string? hotKeyPath,
        string? catalogPath,
        CancellationToken cancel)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(await File.ReadAllBytesAsync(settingsPath, cancel).ConfigureAwait(false));
        if (hotKeyPath is not null && File.Exists(hotKeyPath))
        {
            sha.AppendData(await File.ReadAllBytesAsync(hotKeyPath, cancel).ConfigureAwait(false));
        }

        if (catalogPath is not null && File.Exists(catalogPath))
        {
            var info = new FileInfo(catalogPath);
            sha.AppendData(Encoding.UTF8.GetBytes($"|catalog:{info.Length}"));
        }

        return Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
    }

    private static void TryDeleteTempDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool TryGetBool(JsonElement obj, string prop, out bool value)
    {
        value = false;
        if (obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = el.GetBoolean();
            return true;
        }

        return false;
    }

    private static bool? TryGetNullableBool(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el))
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static bool TryGetInt(JsonElement obj, string prop, out int value)
    {
        value = 0;
        return obj.TryGetProperty(prop, out JsonElement el) &&
               el.ValueKind == JsonValueKind.Number &&
               el.TryGetInt32(out value);
    }

    private static bool TryGetDouble(JsonElement obj, string prop, out double value)
    {
        value = 0.0;
        if (!obj.TryGetProperty(prop, out JsonElement el))
        {
            return false;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value))
        {
            return true;
        }

        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        return false;
    }
}
