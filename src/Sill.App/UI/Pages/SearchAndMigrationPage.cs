#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Sill.App.Services;
using Sill.App.UI.Controls;
using Sill.Contracts;

using WpfButton = System.Windows.Controls.Button;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Sill.App.UI.Pages;

/// <summary>
/// Page 5: 搜词与迁移 — Per-track millisecond offset nudging, integrated multi-source manual
/// lyric search &amp; 1-click bind table, and 1-click read-only Lyricify Fusion habit/cache importer.
/// </summary>
public sealed class SearchAndMigrationPage : IStudioPage
{
    private readonly SceneCoordinator _coordinator;
    private readonly StudioSettingsWriter _writer;
    private readonly StudioThinScrollViewer _scrollViewer;

    // Card 1: Current track & per-track offset
    private readonly TextBlock _trackTitleText;
    private readonly TextBlock _trackSourceText;
    private readonly StudioBadge _bindingModeBadge;
    private readonly WpfButton[] _trackOffsetButtons;
    private readonly TextBlock _trackOffsetReadout;
    private readonly WpfButton _restoreAutoBindBtn;

    // Card 2: Manual search
    private readonly StudioTextField _searchQueryField;
    private readonly WpfButton _searchBtn;
    private readonly StudioChipBar<LyricProvider> _providerChips;
    private readonly StudioInfoBar _staleSearchBanner;
    private readonly TextBlock _searchStatusText;
    private readonly StackPanel _candidatesHost;

    // Card 3: Lyricify Fusion read-only importer
    private readonly WpfButton _importBtn = null!;
    private readonly StudioInfoBar _importOutcomeBar;
    private readonly StackPanel _importDetailsPanel;

    private OverlayScene _latestScene;
    private TrackKey? _lastPrefilledTrackKey;
    private TrackKey? _searchedTrackKey;
    private string _searchedTrackTitle = string.Empty;
    private IReadOnlyList<LyricCandidate> _lastResults = Array.Empty<LyricCandidate>();
    private IReadOnlyList<LyricCandidate>? _lastRenderedResultsRef;
    private bool _lastRenderedHasActiveTrack;
    private bool _lastRenderedIsStale;
    private SourceRef? _lastRenderedManualBind;
    private CancellationTokenSource? _searchCts;
    private bool _userEditedQuery;
    private bool _suppressQueryEditTracking;
    private bool _disposed;

    public SearchAndMigrationPage(
        SceneCoordinator coordinator,
        StudioSettingsWriter writer,
        OverlayScene initialScene)
    {
        _coordinator = coordinator;
        _writer = writer;
        _latestScene = initialScene;

        _scrollViewer = new StudioThinScrollViewer(new Thickness(24, 6, 24, 22));
        var cardsStack = new StackPanel();

        // --- Card 1: 当前播放曲目与单曲时间微调 ---
        _restoreAutoBindBtn = StudioWidgets.CreateButton(
            "恢复自动匹配",
            () =>
            {
                TrackMetadata? track = _latestScene.Media.Track;
                if (track is not null)
                {
                    _ = _coordinator.BindManualLyricAsync(track.Key, null);
                }
            },
            StudioButtonVariant.Ghost,
            StudioIcons.Reset,
            compact: true);

        var trackCard = new SectionCard(
            "当前曲目与单曲时间轴微调",
            "针对当前播放歌曲独立保存毫秒级偏移与词源绑定",
            headerRight: _restoreAutoBindBtn);

        var trackInfoStack = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        _trackTitleText = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = WinShunStudioTokens.PrimaryTextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        trackInfoStack.Children.Add(_trackTitleText);

        var sourceLine = new WrapPanel { Orientation = WpfOrientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
        _bindingModeBadge = new StudioBadge("自动匹配", StudioBadgeKind.Neutral) { Margin = new Thickness(0, 0, 8, 0) };
        _trackSourceText = new TextBlock
        {
            FontSize = 12,
            Foreground = WinShunStudioTokens.SecondaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        sourceLine.Children.Add(_bindingModeBadge);
        sourceLine.Children.Add(_trackSourceText);
        trackInfoStack.Children.Add(sourceLine);
        trackCard.AddRow(trackInfoStack);

        var offsetBar = new WrapPanel { Orientation = WpfOrientation.Horizontal, Margin = new Thickness(0, 4, 0, 2) };
        (string Label, AppCommandKind Cmd)[] offsetSpecs =
        {
            ("-0.5s", AppCommandKind.OffsetMinus500),
            ("-0.1s", AppCommandKind.OffsetMinus100),
            ("重置 0.0s", AppCommandKind.OffsetReset),
            ("+0.1s", AppCommandKind.OffsetPlus100),
            ("+0.5s", AppCommandKind.OffsetPlus500)
        };
        _trackOffsetButtons = new WpfButton[offsetSpecs.Length];
        for (int i = 0; i < offsetSpecs.Length; i++)
        {
            AppCommandKind cmd = offsetSpecs[i].Cmd;
            WpfButton b = StudioWidgets.CreateButton(
                offsetSpecs[i].Label,
                () =>
                {
                    if (_latestScene.Media.Track is not null)
                    {
                        _ = _coordinator.HandleCommandAsync(new AppCommand(cmd));
                    }
                },
                StudioButtonVariant.Secondary,
                compact: true);
            b.Margin = new Thickness(0, 0, 6, 4);
            _trackOffsetButtons[i] = b;
            offsetBar.Children.Add(b);
        }

        _trackOffsetReadout = new TextBlock
        {
            FontSize = 12,
            Foreground = WinShunStudioTokens.AccentCyanBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 4)
        };
        offsetBar.Children.Add(_trackOffsetReadout);
        trackCard.AddRow(offsetBar);
        cardsStack.Children.Add(trackCard);

        // --- Card 2: 多词源手动搜词与一键绑定 ---
        var searchCard = new SectionCard(
            "多词源手动搜词与一键绑定",
            "并行检索网易云 YRC、QQ音乐 QRC、酷狗 KRC 与 LRCLIB 候选词库，一键锁定当前歌曲准确版本");

        var searchBar = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        searchBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _searchQueryField = new StudioTextField("输入「歌名 歌手」检索候选词源…")
        {
            Margin = new Thickness(0, 0, 8, 0)
        };
        _searchQueryField.TextChanged += _ =>
        {
            if (!_suppressQueryEditTracking) _userEditedQuery = true;
        };
        _searchQueryField.EnterPressed += () => _ = ExecuteManualSearchAsync();
        Grid.SetColumn(_searchQueryField, 0);
        searchBar.Children.Add(_searchQueryField);

        _searchBtn = StudioWidgets.CreateButton(
            "搜索词源",
            () => _ = ExecuteManualSearchAsync(),
            StudioButtonVariant.Primary,
            StudioIcons.NavSearch);
        Grid.SetColumn(_searchBtn, 1);
        searchBar.Children.Add(_searchBtn);
        searchCard.AddRow(searchBar);

        _providerChips = new StudioChipBar<LyricProvider>(
            new (string Label, LyricProvider Value)[]
            {
                ("网易云 YRC", LyricProvider.NetEase),
                ("QQ音乐 QRC", LyricProvider.QQMusic),
                ("酷狗 KRC", LyricProvider.Kugou),
                ("LRCLIB", LyricProvider.LRCLIB)
            },
            multiSelect: true);
        _providerChips.SetSelectedMulti(initialScene.Settings.Lyrics.EnabledProviders);
        _providerChips.UserSelectionChanged += selected => _writer.Write(s => s with
        {
            Lyrics = s.Lyrics with { EnabledProviders = selected }
        });
        searchCard.AddRow(SettingRow.Stacked("启用的在线检索词源（至少保留 1 项）", _providerChips));

        WpfButton reSearchCurrentBtn = StudioWidgets.CreateButton(
            "为当前曲目重新搜索",
            () =>
            {
                PrefillFromActiveTrack(force: true);
                _ = ExecuteManualSearchAsync();
            },
            StudioButtonVariant.Secondary,
            compact: true);
        _staleSearchBanner = new StudioInfoBar("", StudioBadgeKind.Warning, trailingAction: reSearchCurrentBtn)
        {
            Visibility = Visibility.Collapsed
        };
        searchCard.AddRow(_staleSearchBanner, withTopDivider: false);

        _searchStatusText = new TextBlock
        {
            Text = "输入「歌名 歌手」并按回车即可并行检索多平台逐字与逐行歌词。",
            FontSize = 12,
            Foreground = WinShunStudioTokens.SecondaryTextBrush,
            Margin = new Thickness(0, 4, 0, 6),
            TextWrapping = TextWrapping.Wrap
        };
        searchCard.AddRow(_searchStatusText, withTopDivider: false);

        _candidatesHost = new StackPanel();
        searchCard.AddRow(_candidatesHost, withTopDivider: false);
        cardsStack.Children.Add(searchCard);

        // --- Card 3: Lyricify Fusion 习惯与缓存迁移 ---
        var migrationCard = new SectionCard(
            "从 Lyricify Fusion 一键只读迁移",
            "安全只读扫描本地 Lyricify Fusion 配置快照、手动绑词记录与时间偏移，绝不改动原软件任何文件");

        _importBtn = StudioWidgets.CreateButton(
            "扫描并只读导入 Lyricify Fusion 习惯与缓存",
            () =>
            {
                _importBtn.IsEnabled = false;
                StudioWidgets.SetButtonLabel(_importBtn, "正在只读扫描并导入…");
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ImportLyricifyBaseline));
            },
            StudioButtonVariant.Secondary,
            StudioIcons.Folder);
        _importBtn.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        migrationCard.AddRow(_importBtn);

        _importOutcomeBar = new StudioInfoBar("", StudioBadgeKind.Neutral) { Visibility = Visibility.Collapsed };
        migrationCard.AddRow(_importOutcomeBar, withTopDivider: false);

        _importDetailsPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(2, 4, 0, 0) };
        migrationCard.AddRow(_importDetailsPanel, withTopDivider: false);

        cardsStack.Children.Add(migrationCard);
        _scrollViewer.Content = cardsStack;
    }

    public UIElement RootElement => _scrollViewer;

    public int RenderedCandidateCount => _candidatesHost.Children.Count;
    public UIElement? FirstRenderedCandidateRow => _candidatesHost.Children.Count > 0 ? _candidatesHost.Children[0] : null;
    public bool IsSearchButtonEnabled => _searchBtn.IsEnabled;

    public Task TriggerSearchAsync(string query)
    {
        _searchQueryField.Text = query;
        return ExecuteManualSearchAsync();
    }

    public void SetPageActive(bool active)
    {
        if (active)
        {
            PrefillFromActiveTrack(force: false);
        }
    }

    public void Apply(StudioSceneSnapshot snapshot, StudioDirtyFlags dirty)
    {
        _latestScene = snapshot.Scene;

        if ((dirty & StudioDirtyFlags.Settings) != 0)
        {
            _providerChips.SetSelectedMulti(snapshot.Scene.Settings.Lyrics.EnabledProviders);
        }

        if ((dirty & (StudioDirtyFlags.Media | StudioDirtyFlags.Lyrics | StudioDirtyFlags.TrackOffset | StudioDirtyFlags.Settings)) != 0)
        {
            RefreshCurrentTrackSection(snapshot.Scene);
            PrefillFromActiveTrack(force: false);
            RefreshStaleBannerAndCandidateBindState();
        }

        if ((dirty & StudioDirtyFlags.ImportOutcome) != 0 && snapshot.LastImportOutcome is not null)
        {
            RenderImportOutcome(snapshot.LastImportOutcome);
        }
    }

    private void PrefillFromActiveTrack(bool force)
    {
        TrackMetadata? track = _latestScene.Media.Track;
        if (track is null || string.IsNullOrWhiteSpace(track.Title))
        {
            return;
        }

        bool trackChangedSincePrefill = !Equals(_lastPrefilledTrackKey, track.Key);
        if (force || string.IsNullOrWhiteSpace(_searchQueryField.Text) || (trackChangedSincePrefill && !_userEditedQuery))
        {
            _suppressQueryEditTracking = true;
            _searchQueryField.Text = $"{track.Title} {track.PrimaryArtist}".Trim();
            _suppressQueryEditTracking = false;
            _userEditedQuery = false;
            _lastPrefilledTrackKey = track.Key;
        }
    }

    private void RefreshCurrentTrackSection(OverlayScene scene)
    {
        TrackMetadata? track = scene.Media.Track;
        bool hasTrack = track is not null && !string.IsNullOrWhiteSpace(track.Title);

        foreach (WpfButton b in _trackOffsetButtons)
        {
            b.IsEnabled = hasTrack;
        }

        if (!hasTrack || track is null)
        {
            _trackTitleText.Text = "暂无正在播放的曲目";
            _bindingModeBadge.Update("待机", StudioBadgeKind.Neutral);
            _trackSourceText.Text = "开始播放音乐后可针对单曲调节偏移或绑定指定歌词（仍可在下方预检搜索词库）";
            _trackOffsetReadout.Text = "单曲偏移：--";
            _restoreAutoBindBtn.IsEnabled = false;
            return;
        }

        string artist = string.IsNullOrWhiteSpace(track.PrimaryArtist) ? "未知歌手" : track.PrimaryArtist;
        _trackTitleText.Text = $"{track.Title} — {artist}";

        SourceRef? manualBound = null;
        if (SceneCoordinator.TryLookupTrackPreference(_coordinator.CurrentUserState.TrackOverrides, track, out TrackPreference pref, out _))
        {
            manualBound = pref.ManualBinding;
        }

        if (manualBound is not null)
        {
            _bindingModeBadge.Update("手动绑定", StudioBadgeKind.Accent);
            _restoreAutoBindBtn.IsEnabled = true;
        }
        else
        {
            _bindingModeBadge.Update("自动匹配", StudioBadgeKind.Neutral);
            _restoreAutoBindBtn.IsEnabled = false;
        }

        if (scene.Lyrics is not null)
        {
            string syncText = FormatSyncLevel(scene.Lyrics.Sync);
            _trackSourceText.Text = $"当前词源：{FormatProviderName(scene.Lyrics.Source.Provider)} · {syncText} ({scene.Lyrics.Lines.Count} 行)";
        }
        else
        {
            _trackSourceText.Text = "当前词源：正在解析或暂无匹配歌词";
        }

        int trackMs = scene.TrackOffsetMs;
        int globalMs = scene.Settings.Lyrics.GlobalOffsetMs;
        double trackSec = trackMs / 1000.0;
        string sign = trackMs > 0 ? "+" : string.Empty;
        string baseOffset = string.Create(CultureInfo.InvariantCulture, $"本曲偏移：{sign}{trackSec:0.0}s ({sign}{trackMs} ms)");
        if (globalMs != 0)
        {
            int totalMs = trackMs + globalMs;
            string gSign = globalMs > 0 ? "+" : string.Empty;
            string tSign = totalMs > 0 ? "+" : string.Empty;
            _trackOffsetReadout.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"{baseOffset} · 叠加全局 {gSign}{globalMs}ms 后合计 {tSign}{totalMs}ms");
        }
        else
        {
            _trackOffsetReadout.Text = baseOffset;
        }
    }

    private async Task ExecuteManualSearchAsync()
    {
        string query = _searchQueryField.Text.Trim();
        TrackMetadata? liveTrack = _latestScene.Media.Track;
        TrackMetadata queryTrack = liveTrack ?? new TrackMetadata(
            new TrackKey($"preview:{query}"),
            query,
            Array.Empty<string>(),
            string.Empty,
            null);

        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(queryTrack.Title))
        {
            _searchStatusText.Text = "请先输入「歌名 歌手」关键词或开始播放曲目。";
            return;
        }

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _searchCts = cts;

        TrackKey? initiatedTrackKey = liveTrack?.Key;
        string initiatedTitle = liveTrack?.Title ?? query;

        // Immediately purge previous track's results so in-flight media ticks can never re-render stale rows under the new track key
        _lastResults = Array.Empty<LyricCandidate>();
        _lastRenderedResultsRef = null;
        _searchedTrackKey = initiatedTrackKey;
        _searchedTrackTitle = initiatedTitle;
        _staleSearchBanner.Visibility = Visibility.Collapsed;
        _searchBtn.IsEnabled = false;
        StudioWidgets.SetButtonLabel(_searchBtn, "检索中…");
        _searchStatusText.Text = "正在并行检索已启用词源…";
        _candidatesHost.Children.Clear();

        try
        {
            IReadOnlyList<LyricCandidate> results = await _coordinator.SearchLyricsAsync(queryTrack, query, cts.Token);
            if (_disposed || cts.IsCancellationRequested || !ReferenceEquals(_searchCts, cts))
            {
                return;
            }

            _searchedTrackKey = initiatedTrackKey;
            _searchedTrackTitle = initiatedTitle;
            _lastResults = results;
            if (results.Count == 0)
            {
                _searchStatusText.Text = "未找到匹配的候选歌词，请尝试精简歌名或检查启用词源。";
                return;
            }

            _searchStatusText.Text = results.Count > 15
                ? $"共检索到 {results.Count} 条候选，展示匹配度最高的前 15 条："
                : $"共检索到 {results.Count} 条候选歌词：";

            RefreshStaleBannerAndCandidateBindState(forceRebuild: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed && ReferenceEquals(_searchCts, cts))
            {
                _searchStatusText.Text = $"检索失败：{ex.Message}";
            }
        }
        finally
        {
            if (!_disposed && ReferenceEquals(_searchCts, cts))
            {
                _searchBtn.IsEnabled = true;
                StudioWidgets.SetButtonLabel(_searchBtn, "搜索词源");
            }
        }
    }

    private void RefreshStaleBannerAndCandidateBindState(bool forceRebuild = false)
    {
        if (_lastResults.Count == 0)
        {
            _staleSearchBanner.Visibility = Visibility.Collapsed;
            return;
        }

        TrackMetadata? currentTrack = _latestScene.Media.Track;
        bool hasActiveTrack = currentTrack is not null && !string.IsNullOrWhiteSpace(currentTrack.Title);
        bool isStale = ComputeIsSearchStale(currentTrack, hasActiveTrack);

        if (isStale)
        {
            string msg = _searchedTrackKey is null
                ? $"当前已开始播放《{currentTrack?.Title}》，下方列表为未播放时的预检结果。"
                : $"播放曲目已切换，下方列表仍为《{_searchedTrackTitle}》的搜索结果。";
            _staleSearchBanner.Update(msg, StudioBadgeKind.Warning);
            _staleSearchBanner.Visibility = Visibility.Visible;
        }
        else
        {
            _staleSearchBanner.Visibility = Visibility.Collapsed;
        }

        RebuildCandidateRows(forceRebuild);
    }

    private bool ComputeIsSearchStale(TrackMetadata? currentTrack, bool hasActiveTrack)
    {
        if (_searchedTrackKey is null)
        {
            // Initiated while idle; if a track started playing later, require re-search before binding
            return hasActiveTrack;
        }
        return !hasActiveTrack || currentTrack is null || !Equals(_searchedTrackKey, currentTrack.Key);
    }

    private void RebuildCandidateRows(bool forceRebuild)
    {
        if (_lastResults.Count == 0)
        {
            _candidatesHost.Children.Clear();
            _lastRenderedResultsRef = null;
            return;
        }

        TrackMetadata? activeTrack = _latestScene.Media.Track;
        bool hasActiveTrack = activeTrack is not null && !string.IsNullOrWhiteSpace(activeTrack.Title);
        bool isStale = ComputeIsSearchStale(activeTrack, hasActiveTrack);

        SourceRef? activeManualBind = null;
        if (hasActiveTrack && activeTrack is not null &&
            SceneCoordinator.TryLookupTrackPreference(_coordinator.CurrentUserState.TrackOverrides, activeTrack, out TrackPreference pref, out _))
        {
            activeManualBind = pref.ManualBinding;
        }

        // Preserve candidate Bind buttons across clock-only SMTC timeline ticks when state is unchanged
        if (!forceRebuild &&
            ReferenceEquals(_lastRenderedResultsRef, _lastResults) &&
            _lastRenderedHasActiveTrack == hasActiveTrack &&
            _lastRenderedIsStale == isStale &&
            Equals(_lastRenderedManualBind, activeManualBind))
        {
            return;
        }

        _lastRenderedResultsRef = _lastResults;
        _lastRenderedHasActiveTrack = hasActiveTrack;
        _lastRenderedIsStale = isStale;
        _lastRenderedManualBind = activeManualBind;
        _candidatesHost.Children.Clear();

        foreach (LyricCandidate cand in _lastResults.Take(15))
        {
            bool isBound = activeManualBind is not null && Equals(activeManualBind, cand.Source);

            var rowBorder = new Border
            {
                Background = WinShunStudioTokens.PillTrackBrush,
                BorderBrush = isBound ? WinShunStudioTokens.AccentSubtleBorderBrush : WinShunStudioTokens.RowDividerBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel();
            var titleWrap = new WrapPanel { Orientation = WpfOrientation.Horizontal };

            (string syncBadgeText, StudioBadgeKind syncKind) = cand.Sync switch
            {
                SyncLevel.SyllableSynced => ("逐字", StudioBadgeKind.Accent),
                SyncLevel.LineSynced => ("逐行", StudioBadgeKind.Neutral),
                _ => ("纯文本", StudioBadgeKind.Neutral)
            };
            titleWrap.Children.Add(new StudioBadge(syncBadgeText, syncKind) { Margin = new Thickness(0, 0, 7, 0) });

            titleWrap.Children.Add(new TextBlock
            {
                Text = $"{cand.Title} — {cand.Artist}",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = WinShunStudioTokens.PrimaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            left.Children.Add(titleWrap);

            string durText = cand.DurationMs is long ms and > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{ms / 60000}:{(ms / 1000) % 60:00}")
                : "--:--";
            string albumText = string.IsNullOrWhiteSpace(cand.Album) ? "单曲" : cand.Album;
            string editionPart = string.IsNullOrWhiteSpace(cand.EditionTag) ? string.Empty : $" · {cand.EditionTag}";
            int scorePct = (int)Math.Round(Math.Clamp(cand.MatchScore, 0.0, 1.0) * 100.0);

            left.Children.Add(new TextBlock
            {
                Text = $"{FormatProviderName(cand.Source.Provider)} · 专辑：{albumText} · 时长 {durText}{editionPart} · 匹配度 {scorePct}%",
                FontSize = 11.5,
                Foreground = WinShunStudioTokens.SecondaryTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 3, 10, 0)
            });

            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            SourceRef capturedSource = cand.Source;
            string capturedTitle = cand.Title;
            TrackKey? expectedTrackKey = _searchedTrackKey;
            WpfButton bindBtn = StudioWidgets.CreateButton(
                isBound ? "已绑定 ✓" : "绑定此词",
                () =>
                {
                    TrackMetadata? target = _latestScene.Media.Track;
                    if (target is not null && expectedTrackKey is not null && Equals(target.Key, expectedTrackKey))
                    {
                        _ = _coordinator.BindManualLyricAsync(target.Key, capturedSource);
                        _searchStatusText.Text = $"已为《{target.Title}》绑定：{capturedTitle} ({FormatProviderName(capturedSource.Provider)})";
                    }
                },
                isBound ? StudioButtonVariant.Primary : StudioButtonVariant.Secondary,
                compact: true);
            bindBtn.IsEnabled = hasActiveTrack && !isStale && !isBound;
            bindBtn.VerticalAlignment = VerticalAlignment.Center;
            if (!hasActiveTrack)
            {
                StudioWidgets.AttachToolTip(bindBtn, "开始播放音乐曲目后即可绑定");
            }
            Grid.SetColumn(bindBtn, 1);
            grid.Children.Add(bindBtn);

            rowBorder.Child = grid;
            _candidatesHost.Children.Add(rowBorder);
        }
    }

    private void RenderImportOutcome(LyricifyImportOutcome outcome)
    {
        _importBtn.IsEnabled = true;
        StudioWidgets.SetButtonLabel(_importBtn, "扫描并只读导入 Lyricify Fusion 习惯与缓存");

        StudioBadgeKind kind = outcome.Imported
            ? StudioBadgeKind.Success
            : (outcome.Warnings.Count > 0 ? StudioBadgeKind.Warning : StudioBadgeKind.Neutral);
        _importOutcomeBar.Update(outcome.Message, kind);
        _importOutcomeBar.Visibility = Visibility.Visible;

        _importDetailsPanel.Children.Clear();
        foreach (string item in outcome.MappedItems.Take(10))
        {
            _importDetailsPanel.Children.Add(new TextBlock
            {
                Text = $"• {item}",
                FontSize = 11.5,
                Foreground = WinShunStudioTokens.SecondaryTextBrush,
                Margin = new Thickness(0, 1, 0, 1)
            });
        }
        if (outcome.MappedItems.Count > 10)
        {
            _importDetailsPanel.Children.Add(new TextBlock
            {
                Text = $"… 其余 {outcome.MappedItems.Count - 10} 项已同步",
                FontSize = 11.5,
                Foreground = WinShunStudioTokens.TertiaryTextBrush,
                Margin = new Thickness(0, 1, 0, 1)
            });
        }
        foreach (string warn in outcome.Warnings)
        {
            string cleanWarn = warn.Replace("[CATALOG_INCOMPLETE]", string.Empty, StringComparison.Ordinal).Trim();
            _importDetailsPanel.Children.Add(new TextBlock
            {
                Text = $"⚠ {cleanWarn}",
                FontSize = 11.5,
                Foreground = WinShunStudioTokens.WarningBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 1)
            });
        }
        _importDetailsPanel.Visibility = _importDetailsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FormatProviderName(LyricProvider provider) => provider switch
    {
        LyricProvider.NetEase => "网易云音乐",
        LyricProvider.QQMusic => "QQ音乐",
        LyricProvider.Kugou => "酷狗音乐",
        LyricProvider.LRCLIB => "LRCLIB",
        _ => "本地词文件"
    };

    private static string FormatSyncLevel(SyncLevel sync) => sync switch
    {
        SyncLevel.SyllableSynced => "逐字同步",
        SyncLevel.LineSynced => "逐行同步",
        SyncLevel.Instrumental => "纯音乐",
        _ => "纯文本"
    };

    public void Dispose()
    {
        _disposed = true;
        if (_searchCts is not null)
        {
            try { _searchCts.Cancel(); } catch { }
            _searchCts.Dispose();
            _searchCts = null;
        }
    }
}
