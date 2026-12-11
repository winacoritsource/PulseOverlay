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
    private readonly SettingsService _settings;
    private readonly ConcurrentDictionary<string, BrowserTabFeed> _browserFeeds = new();
    private readonly ConcurrentDictionary<string, (string DataUrl, string C1, string C2, string C3)> _artCache = new();
    private GlobalSystemMediaTransportControlsSessionManager? _smtcManager;
    private GlobalSystemMediaTransportControlsSession? _activeSession;
    private BrowserTabFeed? _activeBrowserFeed;
    private string _manualSourceId = "";
    private MediaStateSnapshot? _lastRealSnapshot;
    private DateTime _lastRealSnapshotUtc = DateTime.MinValue;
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

    public void UpdateBrowserFeed(BrowserTabFeed feed)
    {
        feed.UpdatedUtc = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(feed.TabId))
            feed.TabId = $"{feed.Browser}:{feed.Platform}";
        _browserFeeds[feed.TabId] = feed;

        // Clean stale feeds older than 25 seconds
        var cutoff = DateTime.UtcNow.AddSeconds(-25);
        foreach (var kv in _browserFeeds)
        {
            if (kv.Value.UpdatedUtc < cutoff)
                _browserFeeds.TryRemove(kv.Key, out _);
        }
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
                double durationSec = timeline != null ? Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds) : 0;
                double posSec = 0;
                if (timeline != null)
                {
                    posSec = Math.Max(0, (timeline.Position - timeline.StartTime).TotalSeconds);
                    if (isPlaying && timeline.LastUpdatedTime != DateTimeOffset.MinValue)
                    {
                        double elapsed = (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalSeconds;
                        if (elapsed > 0 && elapsed < 300) posSec += elapsed;
                    }
                    if (durationSec > 0) posSec = Math.Clamp(posSec, 0, durationSec);
                }

                // Match with a browser extension or embedded WebView2 feed if this SMTC session is a browser/WebView
                var (platform, label) = MapPlatform(appId);
                BrowserTabFeed? matchedFeed = null;
                if (IsBrowserAppId(appId))
                {
                    matchedFeed = MatchBrowserFeed(liveFeeds, appId, props.Title, props.Artist, isPlaying);
                    if (matchedFeed != null)
                    {
                        platform = matchedFeed.Platform;
                        label = string.IsNullOrWhiteSpace(matchedFeed.PlatformLabel) ? PlatformToLabel(platform) : matchedFeed.PlatformLabel;
                        if (matchedFeed.Browser == "embedded") label = $"{label} • Хаб";
                        if (matchedFeed.DurationSec > 1) durationSec = matchedFeed.DurationSec;
                        if (matchedFeed.PositionSec >= 0 && (DateTime.UtcNow - matchedFeed.UpdatedUtc).TotalSeconds < 4)
                        {
                            double feedElapsed = isPlaying ? Math.Max(0, (DateTime.UtcNow - matchedFeed.UpdatedUtc).TotalSeconds) : 0;
                            posSec = matchedFeed.PositionSec + feedElapsed;
                            if (durationSec > 0) posSec = Math.Clamp(posSec, 0, durationSec);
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

                var (artUrl, c1, c2, c3) = await ResolveArtworkAsync(trackKey, props.Thumbnail, matchedFeed?.ThumbnailUrl);

                var controls = playback?.Controls;
                string srcId = $"smtc:{appId}";
                int rank = 0;
                if (preferred != "auto" && (srcId.Equals(preferred, StringComparison.OrdinalIgnoreCase) || platform.Equals(preferred, StringComparison.OrdinalIgnoreCase) || appId.Contains(preferred, StringComparison.OrdinalIgnoreCase)))
                    rank += 1000;
                if (isPlaying) rank += 200;
                if (currentSmtc?.SourceAppUserModelId == appId) rank += 50;
                if (platform is "yandex" or "ytmusic" or "spotify" or "vk" or "soundcloud") rank += 25;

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
                string label = string.IsNullOrWhiteSpace(feed.PlatformLabel) ? PlatformToLabel(feed.Platform) : feed.PlatformLabel;
                if (feed.Browser == "embedded") label = $"{label} (встроенный)";

                string trackKey = BuildTrackKey(feed.Title, feed.Artist);
                var (artUrl, c1, c2, c3) = await ResolveArtworkAsync(trackKey, null, feed.ThumbnailUrl);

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
                    DurationSec = feed.DurationSec,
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
        if (_activeBrowserFeed != null)
            BrowserCommandRequested?.Invoke(_activeBrowserFeed.TabId, "playQueueIndex", index);
    }

    private static BrowserTabFeed? MatchBrowserFeed(List<BrowserTabFeed> feeds, string appId, string smtcTitle, string smtcArtist, bool isPlaying)
    {
        if (feeds.Count == 0) return null;
        string lowApp = appId.ToLowerInvariant();
        bool isWebView = lowApp.Contains("webview") || lowApp.Contains("pulseoverlay");

        var scored = feeds.Select(f =>
        {
            int s = 0;
            bool titleMatch = !string.IsNullOrWhiteSpace(f.Title) &&
                              (smtcTitle.Contains(f.Title, StringComparison.OrdinalIgnoreCase) ||
                               f.Title.Contains(smtcTitle, StringComparison.OrdinalIgnoreCase));
            if (titleMatch) s += 120;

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
            return (Feed: f, Score: s, TitleMatch: titleMatch);
        })
        .Where(x => x.TitleMatch || (isWebView && x.Feed.Browser == "embedded") || x.Score >= 60)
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

    private static (string Platform, string Label) MapPlatform(string appId)
    {
        string a = appId.ToLowerInvariant();
        if (a.Contains("yandex") && a.Contains("music")) return ("yandex", "Яндекс Музыка");
        if (a.Contains("yandex")) return ("yandex", "Яндекс Музыка");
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

    private static string PlatformToLabel(string platform) => platform switch
    {
        "ytmusic" => "YouTube Music",
        "youtube" => "YouTube",
        "yandex" => "Яндекс Музыка",
        "spotify" => "Spotify",
        "vk" => "VK Музыка",
        "soundcloud" => "SoundCloud",
        "apple" => "Apple Music",
        "jam" => "Джем-комната",
        _ => "Плеер"
    };

    private static string BuildTrackKey(string title, string artist) =>
        $"{artist.Trim().ToLowerInvariant()}::{title.Trim().ToLowerInvariant()}";

    private async Task<(string DataUrl, string C1, string C2, string C3)> ResolveArtworkAsync(
        string trackKey,
        IRandomAccessStreamReference? thumbRef,
        string? fallbackUrl)
    {
        if (_artCache.TryGetValue(trackKey, out var cached) && !string.IsNullOrEmpty(cached.DataUrl))
            return cached;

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
                    var (c1, c2, c3) = ExtractPalette(bytes);
                    string mime = string.IsNullOrWhiteSpace(stream.ContentType) ? "image/jpeg" : stream.ContentType;
                    string dataUrl = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
                    var entry = (dataUrl, c1, c2, c3);
                    _artCache[trackKey] = entry;
                    TrimArtCache();
                    return entry;
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(fallbackUrl))
        {
            var entry = (fallbackUrl, "#7c5cff", "#00d4ff", "#a855f7");
            _artCache[trackKey] = entry;
            return entry;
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
