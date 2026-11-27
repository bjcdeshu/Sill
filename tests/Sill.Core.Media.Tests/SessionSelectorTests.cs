#nullable enable
using System;
using System.Collections.Generic;
using Sill.Contracts;
using Sill.Core.Media;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class SessionSelectorTests
{
    [Theory]
    [InlineData("QuarkCloudDrive.exe")]
    [InlineData("com.quark.QuarkCloudDrive")]
    [InlineData("WeChatAppEx.exe")]
    [InlineData("Telegram.TelegramDesktop_8wekyb3d8bbwe!App")]
    [InlineData("OpenAI.Codex_2p2nqsd0c76g0!App")]
    [InlineData("Claude_pzs8sxrjxfjjc!Claude")]
    [InlineData("electron.app.Grok Bot")]
    [InlineData("com.minimax.hub.global")]
    [InlineData("com.wikiadmin.app")]
    [InlineData("无畏契约登录器.exe")]
    [InlineData("RiotGames.Valorant.Client")]
    [InlineData("msedgewebview2.exe")]
    public void DefaultSettings_BlocksNoisyNonMusicSessions(string noisyAppId)
    {
        MediaSettings settings = MediaSettings.CreateDefault();
        Assert.False(SessionSelector.IsSessionAllowed(noisyAppId, noisyAppId, settings));
    }

    [Theory]
    [InlineData("cloudmusic.exe")]
    [InlineData("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App")]
    [InlineData("Spotify.exe")]
    [InlineData("QQMusic.exe")]
    [InlineData("electron.app.YouTube Music for Desktop")]
    [InlineData("PotPlayerMini64.exe")]
    [InlineData("Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic")]
    public void DefaultSettings_AllowsMusicPlayersIncludingYouTubeMusicPwa(string musicAppId)
    {
        MediaSettings settings = MediaSettings.CreateDefault();
        Assert.True(SessionSelector.IsSessionAllowed(musicAppId, musicAppId, settings));
    }

    [Fact]
    public void BrowserSessions_BlockedByDefault_AllowedWhenToggledOrExplicitRule()
    {
        MediaSettings defaults = MediaSettings.CreateDefault();
        Assert.False(SessionSelector.IsSessionAllowed("chrome.exe", "Google Chrome", defaults));
        Assert.False(SessionSelector.IsSessionAllowed("msedge.exe", "Microsoft Edge", defaults));
        Assert.False(SessionSelector.IsSessionAllowed("firefox.exe", "Mozilla Firefox", defaults));

        MediaSettings browsersOn = defaults with { AllowBrowsers = true };
        Assert.True(SessionSelector.IsSessionAllowed("chrome.exe", "Google Chrome", browsersOn));

        MediaSettings explicitAllowQuark = defaults with
        {
            AppRules = new[] { new PlayerRule("*QuarkCloudDrive*", RuleAction.Allow, RuleAction.Allow) }
        };
        Assert.True(SessionSelector.IsSessionAllowed("QuarkCloudDrive.exe", "Quark", explicitAllowQuark));
    }

    [Fact]
    public void SelectBest_EnforcesMusicFirstPriorityOrderAmongPlayingSessions()
    {
        MediaSettings settings = MediaSettings.CreateDefault();
        var candidates = new[]
        {
            new SessionCandidate("s-pot", "PotPlayerMini64.exe", "PotPlayer", PlayState.Playing, HasTrackMetadata: true, HasReportedTimeline: true, IsSystemCurrent: true),
            new SessionCandidate("s-qq", "QQMusic.exe", "QQ Music", PlayState.Playing, HasTrackMetadata: true, HasReportedTimeline: true, IsSystemCurrent: false),
            new SessionCandidate("s-spot", "Spotify.exe", "Spotify", PlayState.Playing, HasTrackMetadata: true, HasReportedTimeline: true, IsSystemCurrent: false),
            new SessionCandidate("s-apple", "AppleInc.AppleMusicWin!App", "Apple Music", PlayState.Playing, HasTrackMetadata: true, HasReportedTimeline: true, IsSystemCurrent: false),
            new SessionCandidate("s-ncm", "cloudmusic.exe", "NetEase Cloud Music", PlayState.Playing, HasTrackMetadata: true, HasReportedTimeline: false, IsSystemCurrent: false)
        };

        SessionCandidate? winner = SessionSelector.SelectBest(candidates, settings);
        Assert.NotNull(winner);
        Assert.Equal("s-ncm", winner.Value.SessionId);
    }

    [Fact]
    public void SelectBest_PlayingSessionBeatsPausedHigherPriorityPlayer()
    {
        MediaSettings settings = MediaSettings.CreateDefault();
        var candidates = new[]
        {
            new SessionCandidate("s-ncm", "cloudmusic.exe", "NetEase Cloud Music", PlayState.Paused, HasTrackMetadata: true, HasReportedTimeline: false, IsSystemCurrent: true),
            new SessionCandidate("s-apple", "AppleInc.AppleMusicWin!App", "Apple Music", PlayState.Playing, HasTrackMetadata: true, HasReportedTimeline: true, IsSystemCurrent: false)
        };

        SessionCandidate? winner = SessionSelector.SelectBest(candidates, settings);
        Assert.NotNull(winner);
        Assert.Equal("s-apple", winner.Value.SessionId);
    }

    [Fact]
    public void SelectBest_PinnedAppOverridesPriorityWhenActive()
    {
        MediaSettings settings = MediaSettings.CreateDefault() with { PinnedAppId = "PotPlayerMini64" };
        var candidates = new[]
        {
            new SessionCandidate("s-ncm", "cloudmusic.exe", "NetEase Cloud Music", PlayState.Playing, HasTrackMetadata: true, HasReportedTimeline: false, IsSystemCurrent: true),
            new SessionCandidate("s-pot", "PotPlayerMini64.exe", "PotPlayer", PlayState.Paused, HasTrackMetadata: true, HasReportedTimeline: true, IsSystemCurrent: false)
        };

        SessionCandidate? winner = SessionSelector.SelectBest(candidates, settings);
        Assert.NotNull(winner);
        Assert.Equal("s-pot", winner.Value.SessionId);
    }

    [Fact]
    public void SelectBest_IgnoresEmptyStoppedGhostSessions()
    {
        MediaSettings settings = MediaSettings.CreateDefault();
        var candidates = new[]
        {
            new SessionCandidate("s-ghost", "cloudmusic.exe", "NetEase Cloud Music", PlayState.Stopped, HasTrackMetadata: false, HasReportedTimeline: false, IsSystemCurrent: true)
        };

        Assert.Null(SessionSelector.SelectBest(candidates, settings));
    }

    [Fact]
    public void TrackIdentity_SplitsCollaborators_PreservesAcDc_NormalizesKey()
    {
        IReadOnlyList<string> multi = TrackIdentity.SplitArtists("椎名林檎 / 宇多田ヒカル");
        Assert.Equal(["椎名林檎", "宇多田ヒカル"], multi);

        IReadOnlyList<string> acdc = TrackIdentity.SplitArtists("AC/DC");
        Assert.Equal(["AC/DC"], acdc);

        TrackKey keyA = TrackIdentity.CreateKey("  From   The Start ", ["Laufey"]);
        TrackKey keyB = TrackIdentity.CreateKey("from the start", ["LAUFEY"]);
        Assert.Equal(keyA, keyB);
        Assert.Equal("from the start|laufey", keyA.Value);
    }
}
