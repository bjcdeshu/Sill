#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Sill.Contracts;
using Sill.Core.Lyrics.Import;
using Sill.Core.Lyrics.Storage;
using Xunit;

namespace Sill.Core.Lyrics.Tests;

public sealed class StateStoreAndHabitImporterTests : IDisposable
{
    private readonly string _tempDir;

    public StateStoreAndHabitImporterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "Sill_StateAndImportTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task JsonUserStateStore_AtomicCommitsOptimisticConcurrencyAndBackupRecovery()
    {
        string settingsPath = Path.Combine(_tempDir, "State", "settings.json");

        using (var store = new JsonUserStateStore(settingsPath))
        {
            UserState initial = await store.ReadAsync(CancellationToken.None);
            Assert.Equal(0, initial.Revision);
            Assert.False(File.Exists(settingsPath)); // Read-only default never writes prematurely

            UserState updated1 = initial with
            {
                Settings = initial.Settings with
                {
                    Appearance = initial.Settings.Appearance with { ScalePercent = 85 }
                }
            };

            Assert.True(await store.TryCommitAsync(0, updated1, CancellationToken.None));
            Assert.False(await store.TryCommitAsync(0, updated1, CancellationToken.None)); // Stale revision rejected

            // Parallel contention: 12 concurrent writers racing on Revision == 1 -> exactly 1 succeeds!
            UserState rev1 = await store.ReadAsync(CancellationToken.None);
            Assert.Equal(1, rev1.Revision);

            Task<bool>[] contenders = Enumerable.Range(0, 12)
                .Select(i => Task.Run(() => store.TryCommitAsync(
                    1,
                    rev1 with
                    {
                        Settings = rev1.Settings with
                        {
                            Lyrics = rev1.Settings.Lyrics with { GlobalOffsetMs = i * 50 }
                        }
                    },
                    CancellationToken.None)))
                .ToArray();

            bool[] outcomes = await Task.WhenAll(contenders);
            Assert.Equal(1, outcomes.Count(x => x));

            UserState rev2 = await store.ReadAsync(CancellationToken.None);
            Assert.Equal(2, rev2.Revision);
        }

        // Corrupt primary settings.json -> store recovers seamlessly from settings.json.bak!
        await File.WriteAllTextAsync(settingsPath, "{ corrupted-json ");
        using (var reopened = new JsonUserStateStore(settingsPath))
        {
            UserState recovered = await reopened.ReadAsync(CancellationToken.None);
            Assert.Equal(1, recovered.Revision);
            Assert.Equal(85, recovered.Settings.Appearance.ScalePercent);
        }
    }

    [Fact]
    public async Task LyricifyHabitImporter_DiscoversAndImportsLockedStoreFixtureInReadOnlyMode()
    {
        string fakePackagesRoot = Path.Combine(_tempDir, "Packages");
        string storeDataRoot = Path.Combine(
            fakePackagesRoot,
            "63265WXRIW.193470E81A0DE_8ybqz4qm5hwha",
            "LocalCache",
            "Roaming",
            "Lyricify",
            "Lyricify Lite");
        Directory.CreateDirectory(storeDataRoot);

        string settingsJsonPath = Path.Combine(storeDataRoot, "Settings.json");
        string hotKeyJsonPath = Path.Combine(storeDataRoot, "HotKey.json");
        string catalogDbPath = Path.Combine(storeDataRoot, "LyricsCatalog.db");
        string versionJsonPath = Path.Combine(storeDataRoot, "VersionInfo.json");

        const string sampleSettings = """
            {
              "language": 1,
              "prefer_simplified_chinese": true,
              "hotkey_notification": false,
              "device_latency": -120,
              "dynamic_lyrics_island": {
                "is_opened": true,
                "byland_mode": false,
                "bold_text": false,
                "font_family": "",
                "duo_line": false,
                "hide_translation": true,
                "is_show_track_info_only": false,
                "background_opacity": 0.54,
                "is_karaoke": true,
                "karaoke_style_float": true,
                "karaoke_style_float_height": -1.0,
                "karaoke_style_word_shine": true,
                "karaoke_chinese_easing": true,
                "auto_hide": true,
                "fullscreen_hide": false,
                "fullscreen_lyrics_auto_hide": true,
                "show_artist_image": true,
                "left_content": 1,
                "right_content": 2,
                "scale": 0.75
              },
              "lyrics": {
                "search_policy": {
                  "prefer_word_synced_lyrics": true
                },
                "lyrics_sources": {
                  "netease_music": { "is_enabled": true },
                  "qq_music": { "is_enabled": true },
                  "kugou_music": { "is_enabled": false },
                  "lrclib": { "is_enabled": true },
                  "apple_music": { "is_enabled": true }
                }
              },
              "sessions": [
                { "id": "QuarkCloudDrive", "is_enabled": false, "is_lyrics_enabled": true },
                { "id": "CustomDesktopPlayer.exe", "is_enabled": false, "is_lyrics_enabled": false }
              ]
            }
            """;

        const string sampleHotKeys = """
            {
              "hotkeys": [
                { "name": "DynamicLyricsIsland", "keyGesture": { "Key": 47, "Modifiers": 5 } },
                { "name": "DesktopLyrics", "keyGesture": { "Key": 66, "Modifiers": 5 } },
                { "name": "RefreshLyrics", "keyGesture": { "Key": 61, "Modifiers": 5 } }
              ]
            }
            """;

        await File.WriteAllTextAsync(settingsJsonPath, sampleSettings);
        await File.WriteAllTextAsync(hotKeyJsonPath, sampleHotKeys);
        await File.WriteAllTextAsync(versionJsonPath, """{"version":"1.3.3.261020-release"}""");

        // Build synthetic LyricsCatalog.db with 1 manual selected_asset_id override
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = catalogDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        using (var conn = new SqliteConnection(csb.ToString()))
        {
            conn.Open();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE catalog_tracks (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    title TEXT NOT NULL,
                    artist TEXT NOT NULL,
                    album TEXT NULL,
                    duration_ms INTEGER NULL,
                    selected_asset_id INTEGER NULL,
                    last_seen_utc TEXT NOT NULL
                );
                CREATE TABLE lyrics_assets (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    track_id INTEGER NOT NULL,
                    origin INTEGER NOT NULL,
                    provider TEXT NULL,
                    payload_json TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                INSERT INTO catalog_tracks (id, title, artist, album, duration_ms, selected_asset_id, last_seen_utc)
                VALUES (1, '清白之年', '朴树', '', NULL, 10, '2026-11-27T10:00:00Z');
                INSERT INTO lyrics_assets (id, track_id, origin, provider, payload_json, created_utc, updated_utc)
                VALUES (10, 1, 0, 'NeteaseMusic', '{"version":2,"providerTrack":{"Identifier":"475072295","SecondaryIdentifier":""}}', '2026-11-27', '2026-11-27');
                """;
            cmd.ExecuteNonQuery();
            conn.Close();
        }

        DateTime beforeWriteTimeUtc = File.GetLastWriteTimeUtc(settingsJsonPath);

        // Hold an active FileShare.ReadWrite handle on Settings.json to simulate running Lyricify Lite.exe!
        await using var simulatedRunningAppHandle = new FileStream(
            settingsJsonPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite);

        var importer = new LyricifyHabitImporter();
        IReadOnlyList<ImportCandidateSource> candidates = await importer.DiscoverAsync(fakePackagesRoot, CancellationToken.None);

        ImportCandidateSource fixtureSource = Assert.Single(candidates, c =>
            string.Equals(Path.GetFullPath(c.RootFolder), Path.GetFullPath(storeDataRoot), StringComparison.OrdinalIgnoreCase));
        Assert.Contains("1.3.3.261020-release", fixtureSource.DisplayLabel);

        UserState baseline = UserState.CreateDefault();
        ImportPreview preview = await importer.BuildPreviewAsync(fixtureSource, baseline, CancellationToken.None);

        // Verify source file was never modified
        Assert.Equal(beforeWriteTimeUtc, File.GetLastWriteTimeUtc(settingsJsonPath));
        Assert.Empty(preview.Warnings);

        AppSettings s = preview.ProposedState.Settings;
        Assert.Equal(100, s.Appearance.ScalePercent);
        Assert.False(s.Appearance.TwoLines);
        Assert.True(s.Appearance.HideTranslation);
        Assert.True(s.Appearance.HideRomanization);
        Assert.Equal(0x8A16161Au, s.Appearance.GlassTintArgb);
        Assert.Equal(-120, s.Lyrics.GlobalOffsetMs);
        Assert.Equal(
            new[] { LyricProvider.NetEase, LyricProvider.QQMusic, LyricProvider.LRCLIB },
            s.Lyrics.EnabledProviders);

        Assert.Contains(s.Media.AppRules, r => r.AppPattern.Contains("CustomDesktopPlayer.exe") && r.SessionRule == RuleAction.Deny);
        Assert.Contains(s.Hotkeys, h => h.Command == AppCommandKind.ToggleVisible && h.Modifiers == (HotModifiers.Alt | HotModifiers.Shift) && h.VirtualKey == 0x44);
        Assert.Contains(s.Hotkeys, h => h.Command == AppCommandKind.RefreshLyrics && h.Modifiers == (HotModifiers.Alt | HotModifiers.Shift) && h.VirtualKey == 0x52);

        // Verify manual binding extracted from LyricsCatalog.db
        KeyValuePair<string, TrackPreference> manualOverride = Assert.Single(preview.ProposedState.TrackOverrides);
        Assert.Equal(new SourceRef(LyricProvider.NetEase, "475072295"), manualOverride.Value.ManualBinding);

        // Re-importing against already-applied state warns about duplicate fingerprint
        ImportPreview secondPreview = await importer.BuildPreviewAsync(fixtureSource, preview.ProposedState, CancellationToken.None);
        Assert.Contains(secondPreview.Warnings, w => w.Contains("already been imported", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(0.50, 90)]
    [InlineData(0.675, 90)]
    [InlineData(0.75, 100)]
    [InlineData(0.825, 110)]
    [InlineData(0.90, 120)]
    [InlineData(1.0125, 135)]
    [InlineData(1.125, 150)]
    [InlineData(1.35, 160)]
    public async Task LyricifyHabitImporter_Calibrates0Point75ScaleTo100PercentAndClampsTo90Through160(
        double lyricifyScale,
        int expectedSillScalePercent)
    {
        string customDir = Path.Combine(_tempDir, $"Scale_{Guid.NewGuid():N}");
        Directory.CreateDirectory(customDir);
        string settingsPath = Path.Combine(customDir, "Settings.json");
        string rawVal = lyricifyScale.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await File.WriteAllTextAsync(
            settingsPath,
            "{\"dynamic_lyrics_island\":{\"scale\":" + rawVal + "}}");

        var importer = new LyricifyHabitImporter();
        var source = new ImportCandidateSource(customDir, settingsPath, null, null, "Custom");
        ImportPreview preview = await importer.BuildPreviewAsync(source, UserState.CreateDefault(), CancellationToken.None);

        Assert.Equal(expectedSillScalePercent, preview.ProposedState.Settings.Appearance.ScalePercent);
        Assert.Equal(UserState.CurrentSchemaVersion, preview.ProposedState.SchemaVersion);
        Assert.Equal(AppearanceSettings.DefaultGlassTintArgb, preview.ProposedState.Settings.Appearance.GlassTintArgb);
    }

    [Fact]
    public async Task JsonUserStateStore_ToleratesLegacyV020FloatingLockedAndRetiredFields()
    {
        string settingsPath = Path.Combine(_tempDir, "LegacyV020", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);

        const string legacyV020Json = """
            {
              "schemaVersion": 2,
              "revision": 3,
              "settings": {
                "appearance": {
                  "shape": "MicroGapPill",
                  "scalePercent": 110,
                  "glassTintArgb": 2316703258,
                  "adaptiveBrightBackdropTint": true,
                  "dockMode": "Floating",
                  "floatingNormalizedX": 0.42,
                  "floatingNormalizedY": 0.80,
                  "floatingLocked": true,
                  "glassBlurEnabled": true
                },
                "hotkeys": [
                  { "command": "ToggleFloatingLock", "modifiers": "Alt", "virtualKey": 76 }
                ]
              },
              "trackOverrides": {},
              "appliedImportFingerprints": []
            }
            """;
        await File.WriteAllTextAsync(settingsPath, legacyV020Json);

        using var store = new JsonUserStateStore(settingsPath);
        UserState loaded = await store.ReadAsync(CancellationToken.None);
        Assert.Equal(2, loaded.SchemaVersion);
        Assert.Equal(3, loaded.Revision);
        Assert.Equal(GlassShape.MicroGapPill, loaded.Settings.Appearance.Shape);
        Assert.Equal(110, loaded.Settings.Appearance.ScalePercent);
        Assert.Equal(AppearanceSettings.LegacyDefaultGlassTintArgb, loaded.Settings.Appearance.GlassTintArgb);
        Assert.Equal(IslandDockMode.Floating, loaded.Settings.Appearance.DockMode);
        Assert.Equal(0.42, loaded.Settings.Appearance.FloatingNormalizedX);
    }
}
