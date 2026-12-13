using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace PulseOverlay.Services;

public sealed class SourceItem
{
    public string Id { get; set; } = "";
    public string Platform { get; set; } = "";
    public string Label { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public bool IsPlaying { get; set; }
    public bool IsActive { get; set; }
}

public sealed class QueueTrackItem
{
    public int Index { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string DurationText { get; set; } = "";
    public string Thumbnail { get; set; } = "";
    public string Url { get; set; } = "";
    public bool IsCurrent { get; set; }
}

public sealed class BrowserTabFeed
{
    public string TabId { get; set; } = "";
    public string Browser { get; set; } = "browser"; // firefox | chrome | edge | embedded
    public string Platform { get; set; } = "youtube"; // ytmusic | youtube | yandex | spotify | vk | soundcloud
    public string PlatformLabel { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string ThumbnailUrl { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public string PlaylistTitle { get; set; } = "";
    public string Category { get; set; } = "";
    public bool? IsMusic { get; set; }
    public bool IsPlaying { get; set; }
    public bool IsAd { get; set; }
    public double PositionSec { get; set; }
    public double DurationSec { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public List<QueueTrackItem> Queue { get; set; } = new();
}

public sealed class MediaStateSnapshot
{
    public bool HasTrack { get; set; }
    public string TrackKey { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string SourceId { get; set; } = "";
    public string Platform { get; set; } = "none";
    public string PlatformLabel { get; set; } = "";
    public string ArtworkDataUrl { get; set; } = "";
    public string PrimaryColor { get; set; } = "#7c5cff";
    public string SecondaryColor { get; set; } = "#00d4ff";
    public string GlowColor { get; set; } = "#9b6dff";
    public bool IsPlaying { get; set; }
    public double PositionSec { get; set; }
    public double DurationSec { get; set; }
    public bool CanPlayPause { get; set; }
    public bool CanNext { get; set; }
    public bool CanPrevious { get; set; }
    public bool CanSeek { get; set; }
    public string PlaylistTitle { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public List<QueueTrackItem> Queue { get; set; } = new();
    public List<SourceItem> Sources { get; set; } = new();
    public long TimestampMs { get; set; }
}

/// <summary>
/// Bridges Windows GlobalSystemMediaTransportControls (Yandex Music, Spotify, Browsers, etc.)
/// with live Browser Companion / Embedded WebView2 feeds for queues, playlists, and rich metadata.
/// </summary>
public sealed class MediaBridgeService : IDisposable
{
    private sealed class TimelineTrackerState
    {
        public string TrackKey = "";
        public double LastRawDur;
        public double LastRawPos;
        public DateTimeOffset LastSmtcUpdated = DateTimeOffset.MinValue;
        public DateTime StaleHoldUntilUtc = DateTime.MinValue;
        public double EstPosSec;
        public DateTime EstAnchorUtc = DateTime.MinValue;
        public DateTime TrackStartedAtUtc = DateTime.MinValue;
        public bool WasPlaying;
    }

    private sealed class ArtCacheEntry
    {
        public string DataUrl = "";
        public string C1 = "#7c5cff";
        public string C2 = "#00d4ff";
        public string C3 = "#a855f7";
        public string FallbackUrl = "";
        public string SmtcHash = "";
        public bool MaybeStale;
        public DateTime CreatedUtc;
    }

    private sealed class SourceArtState
    {
        public string TrackKey = "";
        public string SmtcHash = "";
        public string FallbackUrl = "";
        public string PriorTrackHash = "";
        public string PriorTrackUrl = "";
        public DateTime ChangedAtUtc = DateTime.MinValue;
    }

    private readonly SettingsService _settings;
    private readonly ConcurrentDictionary<string, BrowserTabFeed> _browserFeeds = new();
    private readonly ConcurrentDictionary<string, TimelineTrackerState> _timelineStates = new();
    private readonly ConcurrentDictionary<string, ArtCacheEntry> _artCache = new();
    private readonly ConcurrentDictionary<string, SourceArtState> _lastSourceArt = new();
    private string _lastQueueTabId = "";
    private GlobalSystemMediaTransportControlsSessionManager? _smtcManager;
    private GlobalSystemMediaTransportControlsSession? _activeSession;
    private BrowserTabFeed? _activeBrowserFeed;
    private string _manualSourceId = "";
    private MediaStateSnapshot? _lastRealSnapshot;
    private DateTime _lastRealSnapshotUtc = DateTime.MinValue;
    private DateTime _lastManualSeekUtc = DateTime.MinValue;
    private readonly SemaphoreSlim _pollLock = new(1, 1);

    public MediaStateSnapshot Latest { get; private set; } = new();

    public event Action<MediaStateSnapshot>? StateUpdated;
    public event Action<string, string, object?>? BrowserCommandRequested;

    public MediaBridgeService(SettingsService settings)
    {
        _settings = settings;
    }

    public async Task InitializeAsync()
    {
        try
        {
            _smtcManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        }
        catch
        {
            _smtcManager = null;
        }
    }

    public bool UpdateBrowserFeed(BrowserTabFeed feed)
    {
        feed.UpdatedUtc = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(feed.TabId))
            feed.TabId = $"{feed.Browser}:{feed.Platform}";

        bool important = true;
        if (_browserFeeds.TryGetValue(feed.TabId, out var prev))
        {
            important = !string.Equals(prev.Title, feed.Title, StringComparison.Ordinal)
                     || !string.Equals(prev.Artist, feed.Artist, StringComparison.Ordinal)
                     || prev.IsPlaying != feed.IsPlaying
                     || prev.IsAd != feed.IsAd
                     || !string.Equals(prev.ThumbnailUrl, feed.ThumbnailUrl, StringComparison.Ordinal)
                     || prev.Queue.Count != feed.Queue.Count
                     || Math.Abs(prev.DurationSec - feed.DurationSec) > 1.5;
        }
        if (feed.Queue.Count > 0)
            _lastQueueTabId = feed.TabId;

        _browserFeeds[feed.TabId] = feed;

        // Clean stale feeds older than 25 seconds
        var cutoff = DateTime.UtcNow.AddSeconds(-25);
        foreach (var kv in _browserFeeds)
        {
            if (kv.Value.UpdatedUtc < cutoff)
                _browserFeeds.TryRemove(kv.Key, out _);
        }
        return important;
    }

    public void RemoveBrowserFeed(string tabId)
    {
        if (!string.IsNullOrWhiteSpace(tabId))
            _browserFeeds.TryRemove(tabId, out _);
    }

    public bool HasActiveBrowserExtension => _browserFeeds.Values.Any(f => f.Browser != "embedded" && (DateTime.UtcNow - f.UpdatedUtc).TotalSeconds < 12);
    public bool HasEmbeddedFeed => _browserFeeds.Values.Any(f => f.Browser == "embedded" && (DateTime.UtcNow - f.UpdatedUtc).TotalSeconds < 12);

    public void SelectSource(string sourceId)
    {
        _manualSourceId = sourceId == "auto" ? "" : sourceId;
        _settings.Patch(s => s.PreferredSource = string.IsNullOrEmpty(_manualSourceId) ? "auto" : _manualSourceId);
    }

    public async Task PollOnceAsync()
    {
        if (!await _pollLock.WaitAsync(0)) return;
        try
        {
            var settings = _settings.GetSnapshot();
            var preferred = !string.IsNullOrEmpty(_manualSourceId) ? _manualSourceId : settings.PreferredSource;
            var ignoredArr = settings.IgnoredSources.ToArray();

            var smtcSessions = new List<GlobalSystemMediaTransportControlsSession>();
            try
            {
                var rawSmtc = _smtcManager?.GetSessions();
                if (rawSmtc != null)
                {
                    for (int i = 0; i < rawSmtc.Count; i++)
                        smtcSessions.Add(rawSmtc[i]);
                }
            }
            catch { }
            GlobalSystemMediaTransportControlsSession? currentSmtc = null;
            try { currentSmtc = _smtcManager?.GetCurrentSession(); } catch { }
            var now = DateTime.UtcNow;

            bool skippedAd = false;
            var liveFeeds = _browserFeeds.Values.ToArray()
                .Where(f => (now - f.UpdatedUtc).TotalSeconds < 12)
                .Where(f =>
                {
                    if (f.IsAd || LooksLikeAd(f.Title, f.Artist, f.Album, f.DurationSec))
                    {
                        skippedAd = true;
                        return false;
                    }
                    return f.Browser == "embedded" ||
                           (!IsAppIgnored(f.Browser, ignoredArr) &&
                            !IsAppIgnored(f.Platform, ignoredArr) &&
                            !IsAppIgnored(f.PlatformLabel, ignoredArr));
                })
                .ToList();

            if (preferred != "auto" && IsAppIgnored(preferred, ignoredArr))
                preferred = "auto";

            var candidateSnapshots = new List<(SourceItem Item, GlobalSystemMediaTransportControlsSession? Session, BrowserTabFeed? Feed, MediaStateSnapshot Snap, int Rank)>();

            // 1. Collect all SMTC sessions
            foreach (var session in smtcSessions)
            {
                string appId = session.SourceAppUserModelId ?? "unknown";
                if (IsAppIgnored(appId, ignoredArr))
                    continue;

                var playback = session.GetPlaybackInfo();
                var status = playback?.PlaybackStatus;
                bool isPlaying = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                bool isPausedOrPlaying = isPlaying || status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused;
                if (!isPausedOrPlaying) continue;

                GlobalSystemMediaTransportControlsSessionMediaProperties? props = null;
                try { props = await session.TryGetMediaPropertiesAsync(); } catch { }
                if (props == null || string.IsNullOrWhiteSpace(props.Title)) continue;

                var timeline = session.GetTimelineProperties();
                double rawDur = timeline != null ? Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds) : 0;
                double rawBasePos = timeline != null ? Math.Max(0, (timeline.Position - timeline.StartTime).TotalSeconds) : 0;
                DateTimeOffset smtcUpdated = timeline?.LastUpdatedTime ?? DateTimeOffset.MinValue;
                double durationSec = rawDur;
                double posSec = rawBasePos;
                if (timeline != null && isPlaying && smtcUpdated != DateTimeOffset.MinValue)
                {
                    double elapsed = (DateTimeOffset.UtcNow - smtcUpdated).TotalSeconds;
                    if (elapsed > 0 && elapsed < 300) posSec += elapsed;
                }
                if (durationSec > 0) posSec = Math.Clamp(posSec, 0, durationSec);

                // Match with a browser extension or embedded WebView2 feed ONLY when title matches!
                string lang = settings.Language;
                var (platform, label) = MapPlatform(appId, lang);
                BrowserTabFeed? matchedFeed = null;
                if (IsBrowserAppId(appId))
                {
                    matchedFeed = MatchBrowserFeed(liveFeeds, appId, props.Title, props.Artist, isPlaying);
                    if (matchedFeed != null)
                    {
                        platform = matchedFeed.Platform;
                        string resolvedPlatLabel = PlatformToLabel(platform, lang);
                        label = (platform is "ytmusic" or "youtube" or "yandex" or "spotify" or "vk" or "soundcloud" or "apple" or "jam")
                            ? resolvedPlatLabel
                            : (string.IsNullOrWhiteSpace(matchedFeed.PlatformLabel) ? resolvedPlatLabel : matchedFeed.PlatformLabel);
                        if (matchedFeed.Browser == "embedded") label = $"{label} • {AppStrings.T(lang, "Хаб", "Hub")}";
                        if (matchedFeed.DurationSec > 1) durationSec = matchedFeed.DurationSec;
                        if (matchedFeed.PositionSec >= 0 && (DateTime.UtcNow - matchedFeed.UpdatedUtc).TotalSeconds < 4)
                        {
                            double feedElapsed = isPlaying ? Math.Max(0, (DateTime.UtcNow - matchedFeed.UpdatedUtc).TotalSeconds) : 0;
                            double feedPos = matchedFeed.PositionSec + feedElapsed;
                            if (durationSec > 0) feedPos = Math.Clamp(feedPos, 0, durationSec);
                            // Don't overwrite advancing SMTC progress with a stuck 0 from web WebAudio/preloading <audio>
                            bool feedHasRealPos = matchedFeed.PositionSec > 0.35 || posSec <= 1.2 || Math.Abs(matchedFeed.PositionSec - posSec) < 2.0;
                            if (feedHasRealPos)
                                posSec = feedPos;
                        }
                    }
                }

                string title = !string.IsNullOrWhiteSpace(matchedFeed?.Title) ? matchedFeed.Title : props.Title;
                string artist = !string.IsNullOrWhiteSpace(matchedFeed?.Artist) ? matchedFeed.Artist : (props.Artist ?? "");
                string album = !string.IsNullOrWhiteSpace(matchedFeed?.Album) ? matchedFeed.Album : (props.AlbumTitle ?? "");
                if (matchedFeed?.IsAd == true || LooksLikeAd(title, artist, album, durationSec))
                {
                    skippedAd = true;
                    continue;
                }
                if (settings.MusicOnlyFilter && !LooksLikeMusic(platform, title, artist, durationSec, appId, matchedFeed))
                    continue;
                string trackKey = BuildTrackKey(title, artist);
                string srcId = $"smtc:{appId}";
                bool hasVerifiedFeedDur = matchedFeed != null && matchedFeed.DurationSec > 1;
                (posSec, durationSec) = StabilizeTimeline(
                    srcId, trackKey, isPlaying, posSec, durationSec,
                    hasVerifiedFeedDur ? posSec : rawBasePos,
                    hasVerifiedFeedDur ? DateTimeOffset.UtcNow : smtcUpdated,
                    hasVerifiedFeedDur, now);

                var (artUrl, c1, c2, c3) = await ResolveArtworkAsync(srcId, trackKey, props.Thumbnail, matchedFeed?.ThumbnailUrl, now);

                var controls = playback?.Controls;
                int rank = 0;
                if (preferred != "auto" && (srcId.Equals(preferred, StringComparison.OrdinalIgnoreCase) || platform.Equals(preferred, StringComparison.OrdinalIgnoreCase) || appId.Contains(preferred, StringComparison.OrdinalIgnoreCase)))
                    rank += 1000;
                if (isPlaying) rank += 200;
                if (currentSmtc?.SourceAppUserModelId == appId) rank += 50;
                if (platform is "yandex" or "ytmusic" or "spotify" or "vk" or "soundcloud") rank += 25;
                // If an embedded Hub DOM feed already moved to a newer track while WebView2 SMTC lags, prefer the live feed
                if (matchedFeed == null && (appId.Contains("webview", StringComparison.OrdinalIgnoreCase) || appId.Contains("pulseoverlay", StringComparison.OrdinalIgnoreCase)) &&
                    liveFeeds.Any(f => f.Browser == "embedded" && (now - f.UpdatedUtc).TotalSeconds < 4))
                {
                    rank -= 120;
                }

                var snap = new MediaStateSnapshot
                {
                    HasTrack = true,
                    TrackKey = trackKey,
                    Title = title,
                    Artist = artist,
                    Album = album,
                    SourceId = srcId,
                    Platform = platform,
                    PlatformLabel = label,
                    ArtworkDataUrl = artUrl,
                    PrimaryColor = c1,
                    SecondaryColor = c2,
                    GlowColor = c3,
                    IsPlaying = isPlaying,
                    PositionSec = posSec,
                    DurationSec = durationSec,
                    CanPlayPause = controls?.IsPlayEnabled == true || controls?.IsPauseEnabled == true,
                    CanNext = controls?.IsNextEnabled == true,
                    CanPrevious = controls?.IsPreviousEnabled == true,
                    CanSeek = controls?.IsPlaybackPositionEnabled == true || matchedFeed != null,
                    PlaylistTitle = matchedFeed?.PlaylistTitle ?? "",
                    PageUrl = matchedFeed?.PageUrl ?? "",
                    Queue = matchedFeed?.Queue?.ToList() ?? new List<QueueTrackItem>(),
                    TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };

                var item = new SourceItem
                {
                    Id = srcId,
                    Platform = platform,
                    Label = label,
                    Title = title,
                    Artist = artist,
                    IsPlaying = isPlaying
                };
                candidateSnapshots.Add((item, session, matchedFeed, snap, rank));
            }

            // 2. Also include unmatched live browser / embedded WebView feeds (useful if browser SMTC is off or using Embedded Player!)
            foreach (var feed in liveFeeds)
            {
                if (string.IsNullOrWhiteSpace(feed.Title)) continue;
                bool alreadyPaired = candidateSnapshots.Any(c => c.Feed?.TabId == feed.TabId);
                if (alreadyPaired) continue;

                if (settings.MusicOnlyFilter && !LooksLikeMusic(feed.Platform, feed.Title, feed.Artist, feed.DurationSec, feed.Browser, feed))
                    continue;

                string srcId = $"bridge:{feed.TabId}";
                string lang = settings.Language;
                string resolvedFeedLabel = PlatformToLabel(feed.Platform, lang);
                string label = (feed.Platform is "ytmusic" or "youtube" or "yandex" or "spotify" or "vk" or "soundcloud" or "apple" or "jam")
                    ? resolvedFeedLabel
                    : (string.IsNullOrWhiteSpace(feed.PlatformLabel) ? resolvedFeedLabel : feed.PlatformLabel);
                if (feed.Browser == "embedded") label = $"{label} {AppStrings.T(lang, "(встроенный)", "(built-in)")}";

                string trackKey = BuildTrackKey(feed.Title, feed.Artist);
                var (artUrl, c1, c2, c3) = await ResolveArtworkAsync(srcId, trackKey, null, feed.ThumbnailUrl, now);

                int rank = 0;
                if (preferred != "auto" && (srcId.Equals(preferred, StringComparison.OrdinalIgnoreCase) || feed.Platform.Equals(preferred, StringComparison.OrdinalIgnoreCase)))
                    rank += 1000;
                if (feed.IsPlaying) rank += 190;
                if (feed.Browser == "embedded") rank += 15;

                double posSec = feed.PositionSec;
                if (feed.IsPlaying)
                {
                    double dt = (now - feed.UpdatedUtc).TotalSeconds;
                    if (dt > 0 && dt < 20) posSec += dt;
                }
                if (feed.DurationSec > 0) posSec = Math.Clamp(posSec, 0, feed.DurationSec);
                double feedDur = feed.DurationSec;
                (posSec, feedDur) = StabilizeTimeline(
                    srcId, trackKey, feed.IsPlaying, posSec, feedDur,
                    feed.PositionSec, new DateTimeOffset(feed.UpdatedUtc, TimeSpan.Zero),
                    feedFromDom: true, now);

                var snap = new MediaStateSnapshot
                {
                    HasTrack = true,
                    TrackKey = trackKey,
                    Title = feed.Title,
                    Artist = feed.Artist,
                    Album = feed.Album,
                    SourceId = srcId,
                    Platform = feed.Platform,
                    PlatformLabel = label,
                    ArtworkDataUrl = artUrl,
                    PrimaryColor = c1,
                    SecondaryColor = c2,
                    GlowColor = c3,
                    IsPlaying = feed.IsPlaying,
                    PositionSec = posSec,
                    DurationSec = feedDur,
                    CanPlayPause = true,
                    CanNext = true,
                    CanPrevious = true,
                    CanSeek = feed.DurationSec > 0,
                    PlaylistTitle = feed.PlaylistTitle,
                    PageUrl = feed.PageUrl,
                    Queue = feed.Queue?.ToList() ?? new List<QueueTrackItem>(),
                    TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };

                var item = new SourceItem
                {
                    Id = srcId,
                    Platform = feed.Platform,
                    Label = label,
                    Title = feed.Title,
                    Artist = feed.Artist,
                    IsPlaying = feed.IsPlaying
                };
                candidateSnapshots.Add((item, null, feed, snap, rank));
            }

            if (candidateSnapshots.Count == 0)
            {
                if (skippedAd && _lastRealSnapshot != null && (now - _lastRealSnapshotUtc).TotalSeconds < 25)
                {
                    var held = new MediaStateSnapshot
                    {
                        HasTrack = _lastRealSnapshot.HasTrack,
                        TrackKey = _lastRealSnapshot.TrackKey,
                        Title = _lastRealSnapshot.Title,
                        Artist = _lastRealSnapshot.Artist,
                        Album = _lastRealSnapshot.Album,
                        SourceId = _lastRealSnapshot.SourceId,
                        Platform = _lastRealSnapshot.Platform,
                        PlatformLabel = _lastRealSnapshot.PlatformLabel,
                        ArtworkDataUrl = _lastRealSnapshot.ArtworkDataUrl,
                        PrimaryColor = _lastRealSnapshot.PrimaryColor,
                        SecondaryColor = _lastRealSnapshot.SecondaryColor,
                        GlowColor = _lastRealSnapshot.GlowColor,
                        IsPlaying = false,
                        PositionSec = _lastRealSnapshot.PositionSec,
                        DurationSec = _lastRealSnapshot.DurationSec,
                        CanPlayPause = _lastRealSnapshot.CanPlayPause,
                        CanNext = _lastRealSnapshot.CanNext,
                        CanPrevious = _lastRealSnapshot.CanPrevious,
                        CanSeek = _lastRealSnapshot.CanSeek,
                        PlaylistTitle = _lastRealSnapshot.PlaylistTitle,
                        PageUrl = _lastRealSnapshot.PageUrl,
                        Queue = _lastRealSnapshot.Queue,
                        Sources = _lastRealSnapshot.Sources,
                        TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    };
                    Latest = held;
                    StateUpdated?.Invoke(Latest);
                    return;
                }
                _activeSession = null;
                _activeBrowserFeed = null;
                Latest = new MediaStateSnapshot { HasTrack = false, TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                StateUpdated?.Invoke(Latest);
                return;
            }

            var best = candidateSnapshots.OrderByDescending(c => c.Rank).First();
            _activeSession = best.Session;
            _activeBrowserFeed = best.Feed;

            var sourcesList = candidateSnapshots.Select(c =>
            {
                c.Item.IsActive = c.Snap.SourceId == best.Snap.SourceId;
                return c.Item;
            }).ToList();

            best.Snap.Sources = sourcesList;
            Latest = best.Snap;
            _lastRealSnapshot = best.Snap;
            _lastRealSnapshotUtc = now;
            StateUpdated?.Invoke(Latest);
        }
        finally
        {
            _pollLock.Release();
        }
    }

    public async Task PlayPauseAsync()
    {
        if (_activeBrowserFeed != null && _activeSession == null)
        {
            BrowserCommandRequested?.Invoke(_activeBrowserFeed.TabId, "playPause", null);
            return;
        }
        if (_activeSession != null)
        {
            try { await _activeSession.TryTogglePlayPauseAsync(); } catch { }
        }
        else if (_activeBrowserFeed != null)
        {
            BrowserCommandRequested?.Invoke(_activeBrowserFeed.TabId, "playPause", null);
        }
    }

    public async Task NextAsync()
    {
        if (_activeSession != null)
        {
            try { if (await _activeSession.TrySkipNextAsync()) return; } catch { }
        }
        if (_activeBrowserFeed != null)
            BrowserCommandRequested?.Invoke(_activeBrowserFeed.TabId, "next", null);
    }

    public async Task PreviousAsync()
    {
        if (_activeSession != null)
        {
            try { if (await _activeSession.TrySkipPreviousAsync()) return; } catch { }
        }
        if (_activeBrowserFeed != null)
            BrowserCommandRequested?.Invoke(_activeBrowserFeed.TabId, "prev", null);
    }

    public async Task SeekAsync(double positionSec)
    {
        if (positionSec < 0) positionSec = 0;
        _lastManualSeekUtc = DateTime.UtcNow;
        foreach (var kv in _timelineStates)
        {
            kv.Value.EstPosSec = positionSec;
            kv.Value.EstAnchorUtc = _lastManualSeekUtc;
            kv.Value.LastRawPos = positionSec;
        }
        if (_activeBrowserFeed != null)
            BrowserCommandRequested?.Invoke(_activeBrowserFeed.TabId, "seek", positionSec);

        if (_activeSession != null)
        {
            try
            {
                long ticks = (long)(positionSec * 10_000_000.0);
                await _activeSession.TryChangePlaybackPositionAsync(ticks);
            }
            catch { }
        }
    }

    public void PlayQueueIndex(int index)
    {
        string targetTabId = _activeBrowserFeed?.TabId ?? "";
        if (string.IsNullOrEmpty(targetTabId))
        {
            var latestSnap = Latest;
            if (latestSnap.SourceId.StartsWith("bridge:", StringComparison.Ordinal))
                targetTabId = latestSnap.SourceId["bridge:".Length..];
            else
            {
                var matched = _browserFeeds.Values
                    .Where(f => (DateTime.UtcNow - f.UpdatedUtc).TotalSeconds < 12 && f.Queue.Count > 0)
                    .OrderByDescending(f => f.IsPlaying ? 1 : 0)
                    .ThenByDescending(f => IsTitleCompatible(latestSnap.Title, f.Title) ? 1 : 0)
                    .ThenByDescending(f => f.UpdatedUtc)
                    .FirstOrDefault();
                targetTabId = matched?.TabId ?? _lastQueueTabId;
            }
        }
        if (!string.IsNullOrEmpty(targetTabId))
            BrowserCommandRequested?.Invoke(targetTabId, "playQueueIndex", index);
    }

    internal (double PosSec, double DurSec) StabilizeTimeline(
        string sourceKey,
        string trackKey,
        bool isPlaying,
        double computedPos,
        double rawDur,
        double rawBasePos,
        DateTimeOffset rawUpdatedAt,
        bool feedFromDom,
        DateTime nowUtc)
    {
        var st = _timelineStates.GetOrAdd(sourceKey, _ => new TimelineTrackerState());
        bool isNewTrack = !string.Equals(st.TrackKey, trackKey, StringComparison.Ordinal);

        if (isNewTrack)
        {
            bool staleSmtc = !feedFromDom && !string.IsNullOrEmpty(st.TrackKey) && rawDur > 5 &&
                             Math.Abs(rawDur - st.LastRawDur) < 0.08 &&
                             ((rawUpdatedAt != DateTimeOffset.MinValue && rawUpdatedAt <= st.LastSmtcUpdated) ||
                              (rawBasePos > 3.0 && Math.Abs(rawBasePos - st.LastRawPos) < 2.5));

            st.TrackKey = trackKey;
            st.TrackStartedAtUtc = nowUtc;
            st.WasPlaying = isPlaying;

            if (staleSmtc)
            {
                st.StaleHoldUntilUtc = nowUtc.AddSeconds(3.0);
                st.EstPosSec = 0;
                st.EstAnchorUtc = nowUtc;
                return (0, 0);
            }

            st.StaleHoldUntilUtc = DateTime.MinValue;
            st.LastRawDur = rawDur;
            st.LastRawPos = rawBasePos;
            st.LastSmtcUpdated = rawUpdatedAt;
            st.EstPosSec = computedPos;
            st.EstAnchorUtc = nowUtc;
            return (computedPos, rawDur);
        }

        // Release stale SMTC timeline hold once metadata catches up or 3s passes
        if (!feedFromDom && nowUtc < st.StaleHoldUntilUtc)
        {
            bool updated = (rawUpdatedAt > st.LastSmtcUpdated) ||
                           Math.Abs(rawDur - st.LastRawDur) >= 0.08 ||
                           rawBasePos <= 2.5;
            if (!updated)
                return (0, 0);
            st.StaleHoldUntilUtc = DateTime.MinValue;
        }

        double predicted = st.EstPosSec + (st.WasPlaying ? Math.Max(0, (nowUtc - st.EstAnchorUtc).TotalSeconds) : 0);
        if (rawDur > 0) predicted = Math.Min(predicted, rawDur);

        bool recentSeek = (nowUtc - _lastManualSeekUtc).TotalSeconds < 2.0;
        bool nearEndLoop = st.LastRawDur > 12 && predicted >= st.LastRawDur - 4.0 &&
                           (nowUtc - st.TrackStartedAtUtc).TotalSeconds >= st.LastRawDur - 6.0 &&
                           rawBasePos <= 0.8;

        // Guard against Yandex Music / SMTC players that leave Position=0 and bump LastUpdatedTime every ~1.5s
        // or briefly glitch to <=0.6s while already playing past 2s.
        bool stuckZeroReset = isPlaying && !recentSeek && !nearEndLoop &&
                              rawBasePos <= 0.6 &&
                              (st.LastRawPos <= 0.6 || computedPos <= 1.2) &&
                              predicted > 1.5 && (rawDur <= 0 || predicted < rawDur - 2.0);

        double finalPos = computedPos;
        if (stuckZeroReset)
        {
            finalPos = predicted + (isPlaying ? 0 : 0);
            if (rawDur > 0) finalPos = Math.Clamp(finalPos, 0, rawDur);
        }
        else if (isPlaying)
        {
            st.LastRawPos = rawBasePos;
        }
        else
        {
            st.LastRawPos = rawBasePos;
        }

        st.LastRawDur = rawDur;
        if (rawUpdatedAt != DateTimeOffset.MinValue) st.LastSmtcUpdated = rawUpdatedAt;
        st.EstPosSec = finalPos;
        st.EstAnchorUtc = nowUtc;
        st.WasPlaying = isPlaying;

        return (finalPos, rawDur);
    }

    internal static bool IsTitleCompatible(string? smtcTitle, string? feedTitle)
    {
        if (string.IsNullOrWhiteSpace(smtcTitle) || string.IsNullOrWhiteSpace(feedTitle))
            return false;
        static string Norm(string s)
        {
            s = s.ToLowerInvariant()
                 .Replace(" - youtube music", "")
                 .Replace(" - youtube", "")
                 .Replace(" — яндекс музыка", "")
                 .Replace(" - яндекс музыка", "");
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char ch in s)
                sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
            return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }

        string a = Norm(smtcTitle);
        string b = Norm(feedTitle);
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        if (a == b || a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal))
            return true;

        var wa = a.Split(' ').ToHashSet(StringComparer.Ordinal);
        var wb = b.Split(' ').ToHashSet(StringComparer.Ordinal);
        int common = wa.Count(w => wb.Contains(w));
        int minCount = Math.Min(wa.Count, wb.Count);
        return minCount >= 2 && common >= (int)Math.Ceiling(minCount * 0.65);
    }

    private static BrowserTabFeed? MatchBrowserFeed(List<BrowserTabFeed> feeds, string appId, string smtcTitle, string smtcArtist, bool isPlaying)
    {
        if (feeds.Count == 0) return null;
        string lowApp = appId.ToLowerInvariant();
        bool isWebView = lowApp.Contains("webview") || lowApp.Contains("pulseoverlay");

        var scored = feeds.Select(f =>
        {
            int s = 0;
            bool titleMatch = IsTitleCompatible(smtcTitle, f.Title);
            if (!titleMatch) return (Feed: f, Score: -1, TitleMatch: false);

            s += 120;
            if (!string.IsNullOrWhiteSpace(f.Artist) && !string.IsNullOrWhiteSpace(smtcArtist) &&
                (smtcArtist.Contains(f.Artist, StringComparison.OrdinalIgnoreCase) ||
                 f.Artist.Contains(smtcArtist, StringComparison.OrdinalIgnoreCase)))
                s += 40;

            if (isWebView && f.Browser == "embedded") s += 80;
            else if (lowApp.Contains("firefox") && f.Browser == "firefox") s += 60;
            else if (lowApp.Contains("chrome") && f.Browser == "chrome") s += 60;
            else if (!isWebView && lowApp.Contains("edge") && f.Browser == "edge") s += 60;

            if (f.IsPlaying == isPlaying) s += 20;
            if (f.Queue.Count > 0) s += 10;
            return (Feed: f, Score: s, TitleMatch: true);
        })
        .Where(x => x.TitleMatch)
        .OrderByDescending(x => x.Score)
        .FirstOrDefault();

        return scored.Feed;
    }

    internal static bool IsAppIgnored(string? rawNameOrAppId, IEnumerable<string>? ignoredPatterns)
    {
        if (string.IsNullOrWhiteSpace(rawNameOrAppId) || ignoredPatterns == null) return false;
        string low = rawNameOrAppId.Trim().ToLowerInvariant();
        bool isWebView = low.Contains("webview") || low.Contains("pulseoverlay");
        string fileNoExt = Path.GetFileNameWithoutExtension(low);
        string[] segs = low.Split(new[] { '.', '!', '_', '\\', '/', ':', ' ', '-' }, StringSplitOptions.RemoveEmptyEntries);

        foreach (string rawPat in ignoredPatterns)
        {
            string pat = (rawPat ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(pat)) continue;
            string basePat = pat.EndsWith(".exe", StringComparison.Ordinal) ? pat[..^4] : pat;
            if (string.IsNullOrEmpty(basePat)) continue;

            // Keep PulseHub's embedded WebView2 safe even when msedge.exe is ignored
            if (isWebView && basePat is "edge" or "msedge" or "microsoftedge")
                continue;

            if (low == pat || low == basePat || fileNoExt == pat || fileNoExt == basePat)
                return true;

            if (segs.Any(seg => seg == basePat || seg == pat))
                return true;

            if (basePat is "msedge" or "edge")
            {
                if (!isWebView && (segs.Contains("msedge") || segs.Contains("edge") || segs.Contains("microsoftedge") || low.Contains("microsoft.microsoftedge")))
                    return true;
                continue;
            }

            if (basePat.Length >= 4 && low.Contains(basePat, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IsBrowserAppId(string appId)
    {
        string a = appId.ToLowerInvariant();
        return a.Contains("firefox") || a.Contains("chrome") || a.Contains("msedge") || a.Contains("webview") || a.Contains("pulseoverlay") || a.Contains("opera") || a.Contains("brave") || a.Contains("vivaldi") || a.Contains("browser");
    }

    public static bool LooksLikeAd(string? title, string? artist, string? album, double durationSec)
    {
        string t = (title ?? "").Trim().ToLowerInvariant();
        string ar = (artist ?? "").Trim().ToLowerInvariant();
        string al = (album ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(t)) return false;

        if (t is "advertisement" or "реклама" or "рекламная пауза" or "spotify free" or "яндекс.маркет" or "яндекс маркет")
            return true;
        if (ar is "advertisement" or "реклама" or "spotify" or "яндекс.маркет" or "яндекс маркет" or "яндекс плюс" &&
            (durationSec <= 95 || t.Contains("black friday") || t.Contains("реклам") || t.Contains("скидк") || t.Contains("подписк")))
            return true;
        if ((t.Contains("black friday") || t.Contains("чёрная пятница") || t.Contains("реклама:")) &&
            (string.IsNullOrEmpty(ar) || ar.Contains("яндекс") || ar.Contains("market") || ar.Contains("spotify") || ar.Contains("youtube") || durationSec is > 0 and <= 90))
            return true;
        if (al is "advertisement" or "реклама")
            return true;

        return false;
    }

    private static bool LooksLikeMusic(string platform, string title, double durationSec, string appId = "") =>
        LooksLikeMusic(platform, title, "", durationSec, appId, null);

    public static bool LooksLikeMusic(string platform, string title, string artist, double durationSec, string appId = "", BrowserTabFeed? feed = null)
    {
        if (feed?.IsMusic == false)
            return false;

        string t = (title ?? "").Trim().ToLowerInvariant();
        string ar = (artist ?? "").Trim().ToLowerInvariant();
        string cat = (feed?.Category ?? "").Trim().ToLowerInvariant();
        string pageUrl = (feed?.PageUrl ?? "").Trim().ToLowerInvariant();

        if (pageUrl.Contains("/shorts/", StringComparison.Ordinal))
            return false;

        bool hasNonMusicKeyword = ContainsNonMusicKeyword(t);
        if (hasNonMusicKeyword && feed?.IsMusic != true && cat is not ("music" or "музыка"))
            return false;

        if (platform is "yandex" or "ytmusic" or "spotify" or "vk" or "soundcloud")
        {
            if (durationSec > 0 && durationSec < 22) return false;
            if (hasNonMusicKeyword && durationSec > 600) return false;
            return true;
        }

        string lowApp = (appId ?? "").ToLowerInvariant();
        if (platform == "desktop" &&
            !lowApp.Contains("aimp") && !lowApp.Contains("foobar") && !lowApp.Contains("vlc") &&
            !lowApp.Contains("winamp") && !lowApp.Contains("musicbee") && !lowApp.Contains("apple") && !lowApp.Contains("itunes"))
        {
            return false;
        }

        if (hasNonMusicKeyword)
            return false;

        // Regular YouTube / browser tabs: allow only Music category, YouTube mixes, Music-flagged feeds, or strong song markers
        if (platform is "youtube" or "browser")
        {
            if (feed?.IsMusic == true)
                return durationSec <= 0 || durationSec is >= 20 and <= 1500;

            if (cat.Contains("music", StringComparison.Ordinal) || cat.Contains("музык", StringComparison.Ordinal))
                return durationSec <= 0 || durationSec is >= 20 and <= 1500;

            if (!string.IsNullOrEmpty(cat))
                return false;

            if (pageUrl.Contains("list=rd", StringComparison.Ordinal) || pageUrl.Contains("start_radio=1", StringComparison.Ordinal))
                return true;

            if (durationSec <= 0 || durationSec < 25 || durationSec > 900)
                return false;

            return HasStrongMusicMarker(t, ar);
        }

        if (durationSec > 0 && (durationSec < 30 || durationSec > 1200)) return false;
        return true;
    }

    private static bool ContainsNonMusicKeyword(string t)
    {
        if (string.IsNullOrEmpty(t)) return false;
        string[] blocked =
        {
            "discord", "zoom", "teams", "google meet", "звонок", "встреча", "voice channel",
            "shorts", "#shorts", "трейлер", "trailer", "тизер", "teaser", "подкаст", "podcast",
            "стрим", "stream", "интервью", "interview", "обзор", "распаковк", "unboxing",
            "клавиатур", "мышк", "наушник", "видеокарт", "процессор", "материнк", "сборка пк",
            "чек. описан", "чекай описан", "смотреть описание", "прохождени", "летспле",
            "челлендж", "challenge", "реакци", "reaction", "гайд", "guide", "туториал",
            "tutorial", "влог", "vlog", "нарезк", "хайлайт", "новости", "розыгрыш",
            "конкурс", "итоги", "серия", "выпуск", "gameplay", "walkthrough", "playthrough",
            "review", "benchmark", "devlog", "patch notes", "major update", "как я ", "почему я "
        };
        foreach (string kw in blocked)
        {
            if (t.Contains(kw, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool HasStrongMusicMarker(string t, string ar)
    {
        if (ar.EndsWith("- topic", StringComparison.Ordinal) || ar.EndsWith("vevo", StringComparison.Ordinal))
            return true;
        string[] markers =
        {
            "feat.", "ft.", "official video", "official audio", "official music", "lyric video",
            "lyrics", "(mv)", "[mv]", " mv", "m/v", "remix", "nightcore", "slowed", "reverb",
            "bass boosted", "acoustic", "instrumental", "karaoke", "cover", "rus sub", "ost",
            "kasane teto", "hatsune miku", "vocaloid", "клип", "аудио", "текст"
        };
        foreach (string mk in markers)
        {
            if (t.Contains(mk, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static (string Platform, string Label) MapPlatform(string appId, string? lang = null)
    {
        string a = appId.ToLowerInvariant();
        if (a.Contains("yandex") && a.Contains("music")) return ("yandex", AppStrings.T(lang, "Яндекс Музыка", "Yandex Music"));
        if (a.Contains("yandex")) return ("yandex", AppStrings.T(lang, "Яндекс Музыка", "Yandex Music"));
        if (a.Contains("spotify")) return ("spotify", "Spotify");
        if (a.Contains("applemusic") || a.Contains("itunes")) return ("apple", "Apple Music");
        if (a.Contains("ytm") || a.Contains("youtube")) return ("ytmusic", "YouTube Music");
        if (a.Contains("msedgewebview") || a.Contains("webview") || a.Contains("pulseoverlay")) return ("embedded", "PulseOverlay");
        if (a.Contains("firefox")) return ("browser", "Firefox");
        if (a.Contains("chrome")) return ("browser", "Chrome");
        if (a.Contains("msedge")) return ("browser", "Edge");
        if (a.Contains("opera")) return ("browser", "Opera");
        if (a.Contains("brave")) return ("browser", "Brave");
        if (a.Contains("aimp")) return ("desktop", "AIMP");
        if (a.Contains("foobar")) return ("desktop", "foobar2000");
        if (a.Contains("vlc")) return ("desktop", "VLC");
        return ("desktop", Path.GetFileNameWithoutExtension(appId));
    }

    private static string PlatformToLabel(string platform, string? lang = null) => platform switch
    {
        "ytmusic" => "YouTube Music",
        "youtube" => "YouTube",
        "yandex" => AppStrings.T(lang, "Яндекс Музыка", "Yandex Music"),
        "spotify" => "Spotify",
        "vk" => AppStrings.T(lang, "VK Музыка", "VK Music"),
        "soundcloud" => "SoundCloud",
        "apple" => "Apple Music",
        "jam" => AppStrings.T(lang, "Джем-комната", "Jam Room"),
        _ => AppStrings.T(lang, "Плеер", "Player")
    };

    private static string BuildTrackKey(string title, string artist) =>
        $"{artist.Trim().ToLowerInvariant()}::{title.Trim().ToLowerInvariant()}";

    private async Task<(string DataUrl, string C1, string C2, string C3)> ResolveArtworkAsync(
        string sourceKey,
        string trackKey,
        IRandomAccessStreamReference? thumbRef,
        string? fallbackUrl,
        DateTime nowUtc)
    {
        string cleanFallback = (fallbackUrl ?? "").Trim();
        var srcState = _lastSourceArt.GetOrAdd(sourceKey, _ => new SourceArtState());
        bool sourceTrackSwitched = !string.IsNullOrEmpty(srcState.TrackKey) && !string.Equals(srcState.TrackKey, trackKey, StringComparison.Ordinal);
        if (sourceTrackSwitched)
        {
            srcState.PriorTrackHash = srcState.SmtcHash;
            srcState.PriorTrackUrl = srcState.FallbackUrl;
            srcState.TrackKey = trackKey;
            srcState.ChangedAtUtc = nowUtc;
        }
        else if (string.IsNullOrEmpty(srcState.TrackKey))
        {
            srcState.TrackKey = trackKey;
            srcState.ChangedAtUtc = nowUtc;
        }

        if (_artCache.TryGetValue(trackKey, out var cached) && !string.IsNullOrEmpty(cached.DataUrl))
        {
            bool urlUpdated = !string.IsNullOrEmpty(cleanFallback) && !string.Equals(cached.FallbackUrl, cleanFallback, StringComparison.Ordinal);
            bool retryStale = cached.MaybeStale &&
                              (nowUtc - cached.CreatedUtc).TotalMilliseconds >= 300 &&
                              (nowUtc - srcState.ChangedAtUtc).TotalSeconds < 6.5;
            if (!urlUpdated && !retryStale)
                return (cached.DataUrl, cached.C1, cached.C2, cached.C3);
        }

        string priorHash = srcState.PriorTrackHash;
        string priorUrl = srcState.PriorTrackUrl;

        if (thumbRef != null)
        {
            try
            {
                using IRandomAccessStreamWithContentType stream = await thumbRef.OpenReadAsync();
                uint size = (uint)Math.Min(stream.Size, 2 * 1024 * 1024);
                if (size > 0)
                {
                    var buffer = new Windows.Storage.Streams.Buffer(size);
                    await stream.ReadAsync(buffer, size, InputStreamOptions.None);
                    byte[] bytes = buffer.ToArray();
                    string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                    bool stillWithinGrace = (nowUtc - srcState.ChangedAtUtc).TotalSeconds < 6.0;
                    bool smtcSameAsPrevTrack = stillWithinGrace &&
                                               !string.IsNullOrEmpty(priorHash) &&
                                               string.Equals(hash, priorHash, StringComparison.Ordinal);

                    // If SMTC stream still holds previous track's cover while the DOM feed already has a new cover URL,
                    // show the new DOM cover immediately instead of latching onto the old track's art!
                    if (smtcSameAsPrevTrack && !string.IsNullOrEmpty(cleanFallback) && !string.Equals(cleanFallback, priorUrl, StringComparison.Ordinal))
                    {
                        var domEntry = new ArtCacheEntry
                        {
                            DataUrl = cleanFallback,
                            C1 = "#7c5cff",
                            C2 = "#00d4ff",
                            C3 = "#a855f7",
                            FallbackUrl = cleanFallback,
                            SmtcHash = "",
                            MaybeStale = true,
                            CreatedUtc = nowUtc
                        };
                        _artCache[trackKey] = domEntry;
                        srcState.FallbackUrl = cleanFallback;
                        return (domEntry.DataUrl, domEntry.C1, domEntry.C2, domEntry.C3);
                    }

                    var (c1, c2, c3) = ExtractPalette(bytes);
                    string mime = string.IsNullOrWhiteSpace(stream.ContentType) ? "image/jpeg" : stream.ContentType;
                    string dataUrl = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
                    var entry = new ArtCacheEntry
                    {
                        DataUrl = dataUrl,
                        C1 = c1,
                        C2 = c2,
                        C3 = c3,
                        FallbackUrl = cleanFallback,
                        SmtcHash = hash,
                        MaybeStale = smtcSameAsPrevTrack,
                        CreatedUtc = nowUtc
                    };
                    _artCache[trackKey] = entry;
                    TrimArtCache();
                    srcState.SmtcHash = hash;
                    if (!string.IsNullOrEmpty(cleanFallback)) srcState.FallbackUrl = cleanFallback;
                    return (entry.DataUrl, entry.C1, entry.C2, entry.C3);
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(cleanFallback))
        {
            bool urlSameAsPrev = (nowUtc - srcState.ChangedAtUtc).TotalSeconds < 6.0 &&
                                 !string.IsNullOrEmpty(priorUrl) &&
                                 string.Equals(cleanFallback, priorUrl, StringComparison.Ordinal);
            var entry = new ArtCacheEntry
            {
                DataUrl = cleanFallback,
                C1 = "#7c5cff",
                C2 = "#00d4ff",
                C3 = "#a855f7",
                FallbackUrl = cleanFallback,
                SmtcHash = "",
                MaybeStale = urlSameAsPrev,
                CreatedUtc = nowUtc
            };
            _artCache[trackKey] = entry;
            srcState.FallbackUrl = cleanFallback;
            return (entry.DataUrl, entry.C1, entry.C2, entry.C3);
        }

        return ("", "#7c5cff", "#00d4ff", "#a855f7");
    }

    private void TrimArtCache()
    {
        if (_artCache.Count <= 24) return;
        foreach (var k in _artCache.Keys.Take(8))
            _artCache.TryRemove(k, out _);
    }

    private static (string C1, string C2, string C3) ExtractPalette(byte[] imageBytes)
    {
        try
        {
            using var ms = new MemoryStream(imageBytes);
            using var bmp = new Bitmap(ms);
            var buckets = new Dictionary<int, (long R, long G, long B, int Count, double Score)>();

            int stepX = Math.Max(1, bmp.Width / 16);
            int stepY = Math.Max(1, bmp.Height / 16);

            for (int y = 0; y < bmp.Height; y += stepY)
            {
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    Color p = bmp.GetPixel(x, y);
                    float max = Math.Max(p.R, Math.Max(p.G, p.B)) / 255f;
                    float min = Math.Min(p.R, Math.Min(p.G, p.B)) / 255f;
                    float sat = max > 0.001f ? (max - min) / max : 0f;
                    if (max < 0.16f || (max > 0.96f && sat < 0.12f)) continue;

                    int key = ((p.R / 48) << 6) | ((p.G / 48) << 3) | (p.B / 48);
                    double weight = 1.0 + sat * 4.5 + (max > 0.25f && max < 0.9f ? 1.2 : 0.0);
                    if (buckets.TryGetValue(key, out var cur))
                        buckets[key] = (cur.R + p.R, cur.G + p.G, cur.B + p.B, cur.Count + 1, cur.Score + weight);
                    else
                        buckets[key] = (p.R, p.G, p.B, 1, weight);
                }
            }

            var top = buckets.Values
                .OrderByDescending(b => b.Score)
                .Take(3)
                .Select(b =>
                {
                    int r = Math.Clamp((int)(b.R / Math.Max(1, b.Count)), 30, 255);
                    int g = Math.Clamp((int)(b.G / Math.Max(1, b.Count)), 30, 255);
                    int bl = Math.Clamp((int)(b.B / Math.Max(1, b.Count)), 30, 255);
                    // Normalize vibrancy so colors don't look too muddy
                    int mx = Math.Max(r, Math.Max(g, bl));
                    if (mx > 0 && mx < 160)
                    {
                        float boost = 190f / mx;
                        r = Math.Clamp((int)(r * boost), 0, 255);
                        g = Math.Clamp((int)(g * boost), 0, 255);
                        bl = Math.Clamp((int)(bl * boost), 0, 255);
                    }
                    return $"#{r:X2}{g:X2}{bl:X2}";
                })
                .ToList();

            if (top.Count == 0) return ("#7c5cff", "#00d4ff", "#a855f7");
            string c1 = top[0];
            string c2 = top.Count > 1 ? top[1] : c1;
            string c3 = top.Count > 2 ? top[2] : c2;
            return (c1, c2, c3);
        }
        catch
        {
            return ("#7c5cff", "#00d4ff", "#a855f7");
        }
    }

    public void Dispose()
    {
        _pollLock.Dispose();
    }
}
