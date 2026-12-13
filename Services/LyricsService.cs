using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PulseOverlay.Services;

public sealed class LyricLine
{
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    public string Text { get; set; } = "";
}

public sealed class LyricsPayload
{
    public string TrackKey { get; set; } = "";
    public string Source { get; set; } = "none"; // native | lrclib | custom | url | plain | instrumental | none
    public bool Synced { get; set; }
    public bool Instrumental { get; set; }
    public List<LyricLine> Lines { get; set; } = new();
}

public sealed class LrclibSearchCandidate
{
    public int Id { get; set; }
    public string TrackName { get; set; } = "";
    public string ArtistName { get; set; } = "";
    public string AlbumName { get; set; } = "";
    public double Duration { get; set; }
    public bool Synced { get; set; }
    public string Preview { get; set; } = "";
    public string SyncedLyrics { get; set; } = "";
    public string PlainLyrics { get; set; } = "";
}

/// <summary>
/// Resolves time-synced lyrics from:
/// 1) Native YouTube/YouTube Music/Yandex feeds
/// 2) Custom user-loaded .lrc/.srt/.vtt/text or third-party URLs
/// 3) LRCLIB (/api/get + smart /api/search + manual candidate picker)
/// </summary>
public sealed class LyricsService : IDisposable
{
    private static readonly Regex LrcTimestampRegex = new(@"\[(\d{1,2}):(\d{2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);
    private static readonly Regex SrtVttTimeRegex = new(
        @"(?:(\d{1,2}):)?(\d{1,2}):(\d{2})[.,](\d{3})\s*-->\s*(?:(\d{1,2}):)?(\d{1,2}):(\d{2})[.,](\d{3})",
        RegexOptions.Compiled);
    private static readonly Regex NoiseTagRegex = new(
        @"(\[(?:[^\]]*)\])|(\u3010[^\u3011]*\u3011)|(\((?:[^)]*(?:official|video|audio|lyric|lyrics|visualizer|mv|hd|4k|prod\.|feat\.|ft\.|remix|version|ver\.|live|acoustic|instrumental|karaoke|nightcore|slowed|reverb|sped up|bass|cover|sub|subs|rus|eng|ost|op|ed|edit|mix|full|клип|текст|аудио|кавер|саб|рус)[^)]*)\))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TopicSuffixRegex = new(@"\s*-\s*Topic$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FeatRegex = new(@"\s+(?:feat\.?|ft\.?|при уч\.?)\s+.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly string _cacheDir;
    private readonly ConcurrentDictionary<string, LyricsPayload> _memCache = new();
    private readonly ConcurrentDictionary<string, LyricsPayload> _nativeOverrides = new();
    private readonly ConcurrentDictionary<string, LyricsPayload> _customOverrides = new();

    public event Action<LyricsPayload>? NativeLyricsArrived;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public LyricsService(string appDataDir)
    {
        _cacheDir = Path.Combine(appDataDir, "lyrics_cache");
        Directory.CreateDirectory(_cacheDir);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) PulseOverlay/1.1");
    }

    public void RegisterNativeLyrics(string trackKey, List<LyricLine> lines, string sourceLabel = "native", bool synced = true)
    {
        if (string.IsNullOrWhiteSpace(trackKey) || lines.Count == 0) return;
        if (_customOverrides.ContainsKey(trackKey)) return; // Don't overwrite manual user subtitles

        var clean = FinalizeLines(lines);
        if (clean.Count == 0) return;

        if (_nativeOverrides.TryGetValue(trackKey, out var prev) &&
            prev.Lines.Count == clean.Count &&
            prev.Lines[0].StartMs == clean[0].StartMs &&
            prev.Lines[0].Text == clean[0].Text)
        {
            return;
        }

        var payload = new LyricsPayload
        {
            TrackKey = trackKey,
            Source = sourceLabel,
            Synced = synced,
            Lines = clean
        };
        _nativeOverrides[trackKey] = payload;
        _memCache[trackKey] = payload;
        NativeLyricsArrived?.Invoke(payload);
    }

    public LyricsPayload ApplyCustomText(string trackKey, string rawContent, string sourceLabel = "custom", bool persist = true)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
            return new LyricsPayload { TrackKey = trackKey, Source = "none" };

        var payload = ParseAnySubtitleFormat(trackKey, rawContent, sourceLabel);
        if (!string.IsNullOrWhiteSpace(trackKey) && payload.Lines.Count > 0)
        {
            _customOverrides[trackKey] = payload;
            _memCache[trackKey] = payload;
            if (persist) WriteDiskCache(trackKey, payload);
        }
        return payload;
    }

    public async Task<LyricsPayload> LoadFromUrlAsync(string trackKey, string url, CancellationToken ct, string? lang = null)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException(AppStrings.T(lang, "Некорректная HTTP/HTTPS ссылка.", "Invalid HTTP/HTTPS URL."));

        using var resp = await _http.GetAsync(uri, ct);
        resp.EnsureSuccessStatusCode();
        string body = await resp.Content.ReadAsStringAsync(ct);

        string content = body;
        string trimmed = body.TrimStart();
        if (trimmed.StartsWith("<!", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
        {
            content = ExtractLyricsFromHtml(body);
        }

        return ApplyCustomText(trackKey, content, "url", persist: !string.IsNullOrWhiteSpace(trackKey));
    }

    public async Task<List<LrclibSearchCandidate>> SearchManualAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return new List<LrclibSearchCandidate>();
        try
        {
            string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query.Trim())}";
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return new List<LrclibSearchCandidate>();
            string json = await resp.Content.ReadAsStringAsync(ct);
            var list = JsonSerializer.Deserialize<List<LrclibItem>>(json, JsonOpts) ?? new List<LrclibItem>();

            return list
                .Where(x => !string.IsNullOrWhiteSpace(x.SyncedLyrics) || !string.IsNullOrWhiteSpace(x.PlainLyrics))
                .OrderByDescending(x => !string.IsNullOrWhiteSpace(x.SyncedLyrics))
                .Take(15)
                .Select(x =>
                {
                    string raw = !string.IsNullOrWhiteSpace(x.SyncedLyrics) ? x.SyncedLyrics! : (x.PlainLyrics ?? "");
                    string preview = LrcTimestampRegex.Replace(raw.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "", "").Trim();
                    return new LrclibSearchCandidate
                    {
                        Id = x.Id,
                        TrackName = x.TrackName ?? "",
                        ArtistName = x.ArtistName ?? "",
                        AlbumName = x.AlbumName ?? "",
                        Duration = x.Duration,
                        Synced = !string.IsNullOrWhiteSpace(x.SyncedLyrics),
                        Preview = preview,
                        SyncedLyrics = x.SyncedLyrics ?? "",
                        PlainLyrics = x.PlainLyrics ?? ""
                    };
                })
                .ToList();
        }
        catch
        {
            return new List<LrclibSearchCandidate>();
        }
    }

    public LyricsPayload ApplyLrclibCandidate(string trackKey, LrclibSearchCandidate cand)
    {
        if (!string.IsNullOrWhiteSpace(cand.SyncedLyrics))
        {
            var lines = ParseLrc(cand.SyncedLyrics);
            var payload = new LyricsPayload { TrackKey = trackKey, Source = "lrclib", Synced = true, Lines = lines };
            if (!string.IsNullOrWhiteSpace(trackKey))
            {
                _customOverrides[trackKey] = payload;
                _memCache[trackKey] = payload;
                WriteDiskCache(trackKey, payload);
            }
            return payload;
        }
        return ApplyCustomText(trackKey, cand.PlainLyrics, "plain", persist: !string.IsNullOrWhiteSpace(trackKey));
    }

    public async Task<LyricsPayload> GetLyricsAsync(
        string trackKey,
        string title,
        string artist,
        string album,
        double durationSec,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(trackKey) || string.IsNullOrWhiteSpace(title))
            return new LyricsPayload { TrackKey = trackKey, Source = "none" };

        if (_customOverrides.TryGetValue(trackKey, out var custom))
            return custom;

        if (_nativeOverrides.TryGetValue(trackKey, out var native))
            return native;

        if (_memCache.TryGetValue(trackKey, out var cached))
            return cached;

        var diskCached = TryReadDiskCache(trackKey);
        if (diskCached != null)
        {
            _memCache[trackKey] = diskCached;
            return diskCached;
        }

        var (cleanTitle, cleanArtist) = NormalizeMetadata(title, artist);
        var titleVariants = BuildTitleVariants(cleanTitle);

        LrclibItem? hit = null;
        foreach (var tv in titleVariants)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(cleanArtist))
            {
                hit = await TryGetExactAsync(tv, cleanArtist, album, durationSec, ct);
                if (hit != null && !string.IsNullOrWhiteSpace(hit.SyncedLyrics)) break;
            }
        }

        if (hit == null || string.IsNullOrWhiteSpace(hit.SyncedLyrics))
        {
            foreach (var tv in titleVariants)
            {
                ct.ThrowIfCancellationRequested();
                string query = string.IsNullOrWhiteSpace(cleanArtist) ? tv : $"{cleanArtist} {tv}";
                var searched = await TrySearchAsync(query, cleanTitle, cleanArtist, durationSec, ct);
                if (searched != null)
                {
                    if (hit == null || (!string.IsNullOrWhiteSpace(searched.SyncedLyrics) && string.IsNullOrWhiteSpace(hit.SyncedLyrics)))
                        hit = searched;
                    if (!string.IsNullOrWhiteSpace(hit.SyncedLyrics)) break;
                }
            }
        }

        if ((hit == null || string.IsNullOrWhiteSpace(hit.SyncedLyrics)) && !string.IsNullOrWhiteSpace(cleanArtist))
        {
            ct.ThrowIfCancellationRequested();
            var titleOnlyHit = await TrySearchAsync(titleVariants[0], titleVariants[0], "", durationSec, ct);
            if (titleOnlyHit != null && !string.IsNullOrWhiteSpace(titleOnlyHit.SyncedLyrics))
                hit = titleOnlyHit;
        }

        LyricsPayload result;
        if (hit == null)
        {
            result = new LyricsPayload { TrackKey = trackKey, Source = "none" };
        }
        else if (hit.Instrumental)
        {
            result = new LyricsPayload { TrackKey = trackKey, Source = "instrumental", Instrumental = true };
        }
        else if (!string.IsNullOrWhiteSpace(hit.SyncedLyrics))
        {
            var lines = ParseLrc(hit.SyncedLyrics);
            result = new LyricsPayload
            {
                TrackKey = trackKey,
                Source = "lrclib",
                Synced = lines.Count > 0,
                Lines = lines
            };
        }
        else if (!string.IsNullOrWhiteSpace(hit.PlainLyrics))
        {
            result = ParsePlainLines(trackKey, hit.PlainLyrics, "plain");
        }
        else
        {
            result = new LyricsPayload { TrackKey = trackKey, Source = "none" };
        }

        if (_customOverrides.TryGetValue(trackKey, out var arrivedCustom))
            return arrivedCustom;
        if (_nativeOverrides.TryGetValue(trackKey, out var arrivedNative))
            return arrivedNative;

        _memCache[trackKey] = result;
        if (result.Lines.Count > 0 || result.Instrumental)
            WriteDiskCache(trackKey, result);
        return result;
    }

    public LyricsPayload ParseAnySubtitleFormat(string trackKey, string raw, string sourceLabel)
    {
        // 1. YouTube JSON3 timedtext
        if (raw.TrimStart().StartsWith("{") && raw.Contains("\"events\"", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("events", out var evs) && evs.ValueKind == JsonValueKind.Array)
                {
                    var lines = new List<LyricLine>();
                    foreach (var ev in evs.EnumerateArray())
                    {
                        if (!ev.TryGetProperty("segs", out var segs) || segs.ValueKind != JsonValueKind.Array) continue;
                        long start = ev.TryGetProperty("tStartMs", out var ts) ? ts.GetInt64() : 0;
                        long dur = ev.TryGetProperty("dDurationMs", out var dm) ? dm.GetInt64() : 3000;
                        var sb = new StringBuilder();
                        foreach (var sg in segs.EnumerateArray())
                            if (sg.TryGetProperty("utf8", out var u)) sb.Append(u.GetString());
                        string txt = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
                        if (!string.IsNullOrWhiteSpace(txt))
                            lines.Add(new LyricLine { StartMs = start, EndMs = start + Math.Max(400, dur), Text = txt });
                    }
                    if (lines.Count > 0)
                        return new LyricsPayload { TrackKey = trackKey, Source = sourceLabel, Synced = true, Lines = FinalizeLines(lines) };
                }
            }
            catch { }
        }

        // 2. SRT / VTT
        if (SrtVttTimeRegex.IsMatch(raw))
        {
            var lines = ParseSrtOrVtt(raw);
            if (lines.Count > 0)
                return new LyricsPayload { TrackKey = trackKey, Source = sourceLabel, Synced = true, Lines = lines };
        }

        // 3. LRC
        if (LrcTimestampRegex.IsMatch(raw))
        {
            var lines = ParseLrc(raw);
            if (lines.Count > 0)
                return new LyricsPayload { TrackKey = trackKey, Source = sourceLabel, Synced = true, Lines = lines };
        }

        // 4. Plain text fallback
        return ParsePlainLines(trackKey, raw, sourceLabel);
    }

    private static List<LyricLine> ParseSrtOrVtt(string raw)
    {
        var result = new List<LyricLine>();
        string normalized = raw.Replace("\r\n", "\n");
        foreach (string block in Regex.Split(normalized, @"\n\s*\n"))
        {
            var m = SrtVttTimeRegex.Match(block);
            if (!m.Success) continue;

            long startMs = ParseTimeGroup(m.Groups[1], m.Groups[2], m.Groups[3], m.Groups[4]);
            long endMs = ParseTimeGroup(m.Groups[5], m.Groups[6], m.Groups[7], m.Groups[8]);

            string after = block[(m.Index + m.Length)..];
            string text = Regex.Replace(after, @"<[^>]+>", "");
            text = Regex.Replace(text, @"\s+", " ").Trim();
            if (!string.IsNullOrWhiteSpace(text))
                result.Add(new LyricLine { StartMs = startMs, EndMs = Math.Max(startMs + 400, endMs), Text = text });
        }
        return FinalizeLines(result);
    }

    private static long ParseTimeGroup(Group h, Group m, Group s, Group ms)
    {
        int hrs = h.Success && int.TryParse(h.Value, out int hv) ? hv : 0;
        int min = int.Parse(m.Value, CultureInfo.InvariantCulture);
        int sec = int.Parse(s.Value, CultureInfo.InvariantCulture);
        int milli = int.Parse(ms.Value, CultureInfo.InvariantCulture);
        return ((hrs * 3600L) + (min * 60L) + sec) * 1000L + milli;
    }

    private static LyricsPayload ParsePlainLines(string trackKey, string raw, string sourceLabel)
    {
        var lines = raw
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0 && !l.StartsWith("[") && !l.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
            .Select((line, idx) => new LyricLine { StartMs = idx * 3500L, EndMs = (idx + 1) * 3500L, Text = line })
            .ToList();
        return new LyricsPayload
        {
            TrackKey = trackKey,
            Source = sourceLabel,
            Synced = false,
            Lines = lines
        };
    }

    private static string ExtractLyricsFromHtml(string html)
    {
        // Prioritize dedicated lyrics containers (Genius, AZLyrics-like divs, <pre>) before whole-page strip
        var containerMatches = Regex.Matches(
            html,
            @"<(?:div|section)[^>]+(?:data-lyrics-container=[""']true[""']|class=[""'][^""']*\blyrics\b[^""']*[""'])[^>]*>([\s\S]*?)</div>",
            RegexOptions.IgnoreCase);
        if (containerMatches.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (Match m in containerMatches)
                sb.AppendLine(m.Groups[1].Value);
            string inner = StripHtmlToLines(sb.ToString());
            if (inner.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length >= 3)
                return inner;
        }

        var preMatch = Regex.Match(html, @"<pre[^>]*>([\s\S]*?)</pre>", RegexOptions.IgnoreCase);
        if (preMatch.Success)
        {
            string preText = StripHtmlToLines(preMatch.Groups[1].Value);
            if (preText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length >= 3)
                return preText;
        }

        return StripHtmlToLines(html);
    }

    private static string StripHtmlToLines(string html)
    {
        string cleaned = Regex.Replace(html, @"<(script|style|noscript|svg|header|footer|nav|aside|form|button|select)[^>]*>[\s\S]*?</\1>", "\n", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"<br\s*/?>|</(p|div|li|h[1-6])>", "\n", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"<[^>]+>", " ");
        cleaned = WebUtility.HtmlDecode(cleaned);
        var lines = cleaned.Split('\n')
            .Select(l => Regex.Replace(l, @"\s+", " ").Trim())
            .Where(l => l.Length >= 2 && l.Length <= 140)
            .ToList();
        return string.Join('\n', lines);
    }

    private static List<LyricLine> FinalizeLines(List<LyricLine> input)
    {
        var ordered = input
            .Where(l => !string.IsNullOrWhiteSpace(l.Text))
            .OrderBy(l => l.StartMs)
            .ToList();

        var list = new List<LyricLine>(ordered.Count);
        foreach (var item in ordered)
        {
            string text = Regex.Replace(item.Text, @"\s+", " ").Trim();
            if (list.Count > 0 && list[^1].StartMs == item.StartMs && string.Equals(list[^1].Text, text, StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(new LyricLine { StartMs = Math.Max(0, item.StartMs), EndMs = item.EndMs, Text = text });
        }

        for (int i = 0; i < list.Count; i++)
        {
            long nextStart = (i + 1 < list.Count) ? list[i + 1].StartMs : list[i].StartMs + 5000L;
            if (list[i].EndMs <= list[i].StartMs)
            {
                list[i].EndMs = (i + 1 < list.Count)
                    ? Math.Max(list[i].StartMs + 400, Math.Min(nextStart, list[i].StartMs + 5000))
                    : list[i].StartMs + 5000;
            }
            else if (i + 1 < list.Count && list[i].EndMs > nextStart)
            {
                // Cap overlapping SRT/ASR cues so active highlight/karaoke never spills into next line
                list[i].EndMs = Math.Max(list[i].StartMs + 400, nextStart);
            }
        }
        return list;
    }

    private async Task<LrclibItem?> TryGetExactAsync(string title, string artist, string album, double durationSec, CancellationToken ct)
    {
        try
        {
            var sb = new StringBuilder("https://lrclib.net/api/get?");
            sb.Append("track_name=").Append(Uri.EscapeDataString(title));
            sb.Append("&artist_name=").Append(Uri.EscapeDataString(artist));
            if (!string.IsNullOrWhiteSpace(album))
                sb.Append("&album_name=").Append(Uri.EscapeDataString(album));
            if (durationSec > 5)
                sb.Append("&duration=").Append(((int)Math.Round(durationSec)).ToString(CultureInfo.InvariantCulture));

            using var resp = await _http.GetAsync(sb.ToString(), ct);
            if (!resp.IsSuccessStatusCode) return null;
            return JsonSerializer.Deserialize<LrclibItem>(await resp.Content.ReadAsStringAsync(ct), JsonOpts);
        }
        catch { return null; }
    }

    private async Task<LrclibItem?> TrySearchAsync(string query, string targetTitle, string targetArtist, double durationSec, CancellationToken ct)
    {
        try
        {
            string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}";
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var list = JsonSerializer.Deserialize<List<LrclibItem>>(await resp.Content.ReadAsStringAsync(ct), JsonOpts);
            if (list == null || list.Count == 0) return null;

            return list
                .Where(x => !string.IsNullOrWhiteSpace(x.SyncedLyrics) || !string.IsNullOrWhiteSpace(x.PlainLyrics) || x.Instrumental)
                .OrderByDescending(x => ScoreMatch(x, targetTitle, targetArtist, durationSec))
                .FirstOrDefault();
        }
        catch { return null; }
    }

    private static double ScoreMatch(LrclibItem item, string targetTitle, string targetArtist, double durationSec)
    {
        double score = 0;
        if (!string.IsNullOrWhiteSpace(item.SyncedLyrics)) score += 100;
        else if (!string.IsNullOrWhiteSpace(item.PlainLyrics)) score += 20;

        string tItem = item.TrackName?.Trim().ToLowerInvariant() ?? "";
        string tTarget = targetTitle.Trim().ToLowerInvariant();
        if (tItem == tTarget) score += 60;
        else if (tItem.Contains(tTarget) || tTarget.Contains(tItem)) score += 30;

        if (!string.IsNullOrWhiteSpace(targetArtist))
        {
            string aItem = item.ArtistName?.Trim().ToLowerInvariant() ?? "";
            string aTarget = targetArtist.Trim().ToLowerInvariant();
            if (aItem == aTarget) score += 50;
            else if (aItem.Contains(aTarget) || aTarget.Contains(aItem)) score += 25;
        }

        if (durationSec > 5 && item.Duration > 5)
        {
            double diff = Math.Abs(item.Duration - durationSec);
            if (diff <= 3) score += 45;
            else if (diff <= 8) score += 25;
            else if (diff > 25) score -= 40;
        }
        return score;
    }

    private static (string Title, string Artist) NormalizeMetadata(string rawTitle, string rawArtist)
    {
        string title = NoiseTagRegex.Replace(rawTitle, " ").Trim();
        string artist = TopicSuffixRegex.Replace(rawArtist ?? "", "").Trim();
        artist = FeatRegex.Replace(artist, "").Trim();

        if (title.Contains(" - ") && (string.IsNullOrWhiteSpace(artist) || artist.Contains("YouTube", StringComparison.OrdinalIgnoreCase)))
        {
            var parts = title.Split(" - ", 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[0].Length > 1 && parts[1].Length > 1)
            {
                artist = FeatRegex.Replace(parts[0], "").Trim();
                title = parts[1];
            }
        }

        title = Regex.Replace(title, @"\s{2,}", " ").Trim();
        return (title, artist);
    }

    private static List<string> BuildTitleVariants(string cleanTitle)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(cleanTitle)) list.Add(cleanTitle);

        if (cleanTitle.Contains(" / "))
        {
            var left = cleanTitle.Split(" / ", 2, StringSplitOptions.TrimEntries)[0];
            if (!string.IsNullOrWhiteSpace(left) && !list.Contains(left)) list.Add(left);
        }

        string noParens = Regex.Replace(cleanTitle, @"\s*\([^)]*\)", "").Trim();
        if (!string.IsNullOrWhiteSpace(noParens) && !list.Contains(noParens)) list.Add(noParens);

        string noFeat = FeatRegex.Replace(noParens, "").Trim();
        if (!string.IsNullOrWhiteSpace(noFeat) && !list.Contains(noFeat)) list.Add(noFeat);

        return list;
    }

    public static List<LyricLine> ParseLrc(string lrc)
    {
        var result = new List<LyricLine>();
        foreach (string rawLine in lrc.Split('\n'))
        {
            var matches = LrcTimestampRegex.Matches(rawLine);
            if (matches.Count == 0) continue;

            string text = LrcTimestampRegex.Replace(rawLine, "").Trim();
            foreach (Match m in matches)
            {
                if (!int.TryParse(m.Groups[1].Value, out int mins)) continue;
                if (!int.TryParse(m.Groups[2].Value, out int secs)) continue;
                int ms = 0;
                if (m.Groups[3].Success)
                {
                    string frac = m.Groups[3].Value;
                    if (frac.Length == 1) ms = int.Parse(frac) * 100;
                    else if (frac.Length == 2) ms = int.Parse(frac) * 10;
                    else ms = int.Parse(frac[..3]);
                }
                long startMs = (mins * 60L + secs) * 1000L + ms;
                if (!string.IsNullOrWhiteSpace(text))
                    result.Add(new LyricLine { StartMs = startMs, Text = text });
            }
        }

        return FinalizeLines(result);
    }

    private string CachePath(string trackKey)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(trackKey.ToLowerInvariant()));
        return Path.Combine(_cacheDir, Convert.ToHexString(hash)[..24] + ".json");
    }

    private LyricsPayload? TryReadDiskCache(string trackKey)
    {
        try
        {
            string path = CachePath(trackKey);
            if (!File.Exists(path)) return null;
            if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalDays > 14) return null;
            return JsonSerializer.Deserialize<LyricsPayload>(File.ReadAllText(path), JsonOpts);
        }
        catch { return null; }
    }

    private void WriteDiskCache(string trackKey, LyricsPayload payload)
    {
        try { File.WriteAllText(CachePath(trackKey), JsonSerializer.Serialize(payload, JsonOpts)); } catch { }
    }

    public void Dispose() => _http.Dispose();

    private sealed class LrclibItem
    {
        public int Id { get; set; }
        public string? TrackName { get; set; }
        public string? ArtistName { get; set; }
        public string? AlbumName { get; set; }
        public double Duration { get; set; }
        public bool Instrumental { get; set; }
        public string? PlainLyrics { get; set; }
        public string? SyncedLyrics { get; set; }
    }
}
