using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PulseOverlay.Services;

/// <summary>
/// Local HTTP + WebSocket server connecting the desktop overlay with:
/// 1) Companion browser extension (Firefox / Chrome / Edge) for YouTube Music, Yandex Music, YouTube captions & playlists
/// 2) Embedded WebView2 mini-player hub
/// 3) Collaborative Jam Room web guests (/jam)
/// </summary>
public sealed class LocalServerService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly MediaBridgeService _media;
    private readonly LyricsService _lyrics;
    private readonly JamService _jam;

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<string, WebSocket> _sockets = new();
    private readonly ConcurrentDictionary<string, string> _socketTypes = new(); // id -> extension | jam
    private readonly ConcurrentQueue<object> _pendingHttpCommands = new();
    private DateTime _lastExtensionPingUtc = DateTime.MinValue;
    private string _connectedBrowser = "";
    private LyricsPayload _currentLyrics = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public bool IsRunning { get; private set; }
    public bool HasLiveExtensionBridge =>
        _socketTypes.Values.Any(v => v == "extension") ||
        (DateTime.UtcNow - _lastExtensionPingUtc).TotalSeconds < 20;
    public string ConnectedExtensionBrowser => HasLiveExtensionBridge ? _connectedBrowser : "";

    public LocalServerService(SettingsService settings, MediaBridgeService media, LyricsService lyrics, JamService jam)
    {
        _settings = settings;
        _media = media;
        _lyrics = lyrics;
        _jam = jam;
    }

    public void Start()
    {
        if (IsRunning) return;
        _cts = new CancellationTokenSource();
        int port = _settings.Current.BridgePort;

        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add($"http://localhost:{port}/");

        try
        {
            _listener.Start();
            IsRunning = true;
            _ = AcceptLoopAsync(_cts.Token);
        }
        catch
        {
            IsRunning = false;
        }
    }

    public void SendCommandToTab(string tabId, string action, object? value)
    {
        var cmdObj = new { type = "command", tabId, action, value };
        string payload = JsonSerializer.Serialize(cmdObj, JsonOpts);
        bool sentViaWs = BroadcastToRole("extension", payload);
        if (!sentViaWs)
        {
            while (_pendingHttpCommands.Count > 12) _pendingHttpCommands.TryDequeue(out _);
            _pendingHttpCommands.Enqueue(cmdObj);
        }
    }

    public void BroadcastEqSettings()
    {
        string payload = JsonSerializer.Serialize(new
        {
            type = "eqSettings",
            eq = new
            {
                enabled = _settings.Current.EqEnabled,
                gains = _settings.Current.EqGains,
                preampDb = _settings.Current.EqPreampDb
            }
        }, JsonOpts);
        BroadcastToRole("extension", payload);
    }

    public void UpdateCurrentLyrics(LyricsPayload lyrics)
    {
        _currentLyrics = lyrics ?? new LyricsPayload();
    }

    public void BroadcastJamSync()
    {
        var jamSnap = _jam.GetSnapshot();
        if (!jamSnap.Active) return;
        var media = _media.Latest;
        string payload = JsonSerializer.Serialize(new
        {
            type = "jamSync",
            jam = jamSnap,
            media = new
            {
                media.HasTrack,
                media.Title,
                media.Artist,
                media.PlatformLabel,
                media.ArtworkDataUrl,
                media.PageUrl,
                media.IsPlaying,
                media.PositionSec,
                media.DurationSec
            },
            lyrics = _currentLyrics
        }, JsonOpts);
        BroadcastToRole("jam", payload);
    }

    private bool BroadcastToRole(string role, string json)
    {
        bool any = false;
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        foreach (var kv in _sockets)
        {
            if (_socketTypes.TryGetValue(kv.Key, out var r) && r == role && kv.Value.State == WebSocketState.Open)
            {
                any = true;
                _ = kv.Value.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        return any;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
        {
            try
            {
                var ctx = await _listener.GetContextAsync();
                _ = Task.Run(() => HandleRequestAsync(ctx, ct), ct);
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private static bool IsLocalDirectRequest(HttpListenerContext ctx)
    {
        if (!ctx.Request.IsLocal) return false;
        if (!string.IsNullOrEmpty(ctx.Request.Headers["CF-Connecting-IP"])) return false;
        if (!string.IsNullOrEmpty(ctx.Request.Headers["X-Forwarded-For"])) return false;
        if (!string.IsNullOrEmpty(ctx.Request.Headers["X-Real-IP"])) return false;
        string host = (ctx.Request.Headers["Host"] ?? "").ToLowerInvariant();
        if (!string.IsNullOrEmpty(host) &&
            !host.StartsWith("127.0.0.1") &&
            !host.StartsWith("localhost"))
            return false;
        return true;
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        string path = ctx.Request.Url?.AbsolutePath ?? "/";
        bool isLocalDirect = IsLocalDirectRequest(ctx);

        if (ctx.Request.IsWebSocketRequest)
        {
            await HandleWebSocketAsync(ctx, isLocalDirect, ct);
            return;
        }

        ctx.Response.Headers.Add("Access-Control-Allow-Origin", "*");
        ctx.Response.Headers.Add("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
        ctx.Response.Headers.Add("Access-Control-Allow-Headers", "Content-Type");

        if (ctx.Request.HttpMethod == "OPTIONS")
        {
            ctx.Response.StatusCode = 204;
            ctx.Response.Close();
            return;
        }

        if (path == "/api/state")
        {
            var json = JsonSerializer.Serialize(new
            {
                media = _media.Latest,
                jam = _jam.GetSnapshot(),
                lyrics = _currentLyrics,
                extensionConnected = isLocalDirect && (HasLiveExtensionBridge || _media.HasActiveBrowserExtension),
                extensionBrowser = isLocalDirect ? ConnectedExtensionBrowser : ""
            }, JsonOpts);
            await WriteResponseAsync(ctx, "application/json; charset=utf-8", json);
            return;
        }

        if (path == "/api/bridge" && ctx.Request.HttpMethod == "POST")
        {
            if (!isLocalDirect)
            {
                ctx.Response.StatusCode = 403;
                await WriteResponseAsync(ctx, "application/json; charset=utf-8", "{\"error\":\"local_only\"}");
                return;
            }
            using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            string body = await sr.ReadToEndAsync();
            if (!string.IsNullOrWhiteSpace(body))
                HandleSocketMessage("http-bridge", body, "", allowExtension: true);

            var cmds = new List<object>();
            while (_pendingHttpCommands.TryDequeue(out var c)) cmds.Add(c);
            string respJson = JsonSerializer.Serialize(new
            {
                ok = true,
                commands = cmds,
                eq = new
                {
                    enabled = _settings.Current.EqEnabled,
                    gains = _settings.Current.EqGains,
                    preampDb = _settings.Current.EqPreampDb
                }
            }, JsonOpts);
            await WriteResponseAsync(ctx, "application/json; charset=utf-8", respJson);
            return;
        }

        if (path.StartsWith("/jam", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.Request.HttpMethod == "POST" && path == "/jam/add")
            {
                using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                string body = await sr.ReadToEndAsync();
                using var doc = JsonDocument.Parse(body);
                var r = doc.RootElement;
                string url = r.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                string title = r.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                string artist = r.TryGetProperty("artist", out var a) ? a.GetString() ?? "" : "";
                string guestFallback = AppStrings.T(_settings.Current.Language, "Гость", "Guest");
                string name = r.TryGetProperty("name", out var n) ? n.GetString() ?? guestFallback : guestFallback;
                _jam.AddTrackToQueue(title, artist, url, name);
                BroadcastJamSync();
                await WriteResponseAsync(ctx, "application/json; charset=utf-8", "{\"ok\":true}");
                return;
            }
            string? qLang = ctx.Request.QueryString["lang"];
            string reqLang = !string.IsNullOrWhiteSpace(qLang)
                ? (AppStrings.IsEnglish(qLang) ? "en" : "ru")
                : _settings.Current.Language;
            await WriteResponseAsync(ctx, "text/html; charset=utf-8", BuildJamWebHtml(reqLang));
            return;
        }

        await WriteResponseAsync(ctx, "application/json; charset=utf-8", "{\"service\":\"PulseOverlay\",\"status\":\"ok\"}");
    }

    private async Task HandleWebSocketAsync(HttpListenerContext ctx, bool isLocalDirect, CancellationToken ct)
    {
        WebSocket? ws = null;
        string id = Guid.NewGuid().ToString("N")[..10];
        string participantName = "";
        try
        {
            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            ws = wsCtx.WebSocket;
            _sockets[id] = ws;
            bool isJamPath = ctx.Request.Url?.AbsolutePath.Contains("jam") == true;
            string role = (!isLocalDirect || isJamPath) ? "jam" : "extension";
            _socketTypes[id] = role;
            if (role == "extension") _lastExtensionPingUtc = DateTime.UtcNow;

            if (role == "jam")
                BroadcastJamSync();

            var ms = new MemoryStream();
            var buf = new byte[32 * 1024];
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                        return;
                    }
                    ms.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                string msg = Encoding.UTF8.GetString(ms.ToArray());
                participantName = HandleSocketMessage(id, msg, participantName, allowExtension: isLocalDirect);
            }
        }
        catch { }
        finally
        {
            _sockets.TryRemove(id, out _);
            _socketTypes.TryRemove(id, out _);
            if (!string.IsNullOrEmpty(participantName))
            {
                _jam.UnregisterWebParticipant(participantName);
                BroadcastJamSync();
            }
            ws?.Dispose();
        }
    }

    private string HandleSocketMessage(string socketId, string json, string currentParticipant, bool allowExtension)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";

            if (type == "extensionHello" && allowExtension)
            {
                if (_sockets.ContainsKey(socketId)) _socketTypes[socketId] = "extension";
                _lastExtensionPingUtc = DateTime.UtcNow;
                string br = root.TryGetProperty("browser", out var brEl) ? brEl.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(br)) _connectedBrowser = br;
            }
            else if (type == "tabState" && allowExtension)
            {
                if (_sockets.ContainsKey(socketId)) _socketTypes[socketId] = "extension";
                _lastExtensionPingUtc = DateTime.UtcNow;
                var feed = JsonSerializer.Deserialize<BrowserTabFeed>(root.GetProperty("data").GetRawText(), JsonOpts);
                if (feed != null)
                {
                    if (!string.IsNullOrWhiteSpace(feed.Browser)) _connectedBrowser = feed.Browser;
                    if (_media.UpdateBrowserFeed(feed))
                        _ = _media.PollOnceAsync();
                    if (root.TryGetProperty("lyrics", out var lyr) && lyr.ValueKind == JsonValueKind.Array)
                    {
                        var lines = JsonSerializer.Deserialize<List<LyricLine>>(lyr.GetRawText(), JsonOpts);
                        if (lines != null && lines.Count > 0 && !string.IsNullOrWhiteSpace(feed.Title))
                        {
                            string key = $"{feed.Artist.Trim().ToLowerInvariant()}::{feed.Title.Trim().ToLowerInvariant()}";
                            _lyrics.RegisterNativeLyrics(key, lines, "native");
                        }
                    }
                }
            }
            else if (type == "tabClosed" && allowExtension)
            {
                _lastExtensionPingUtc = DateTime.UtcNow;
                string tabId = root.TryGetProperty("tabId", out var tid) ? tid.GetString() ?? "" : "";
                _media.RemoveBrowserFeed(tabId);
            }
            else if (type == "jamJoin")
            {
                _socketTypes[socketId] = "jam";
                string guestFallback = AppStrings.T(_settings.Current.Language, "Гость", "Guest");
                string nick = root.TryGetProperty("nickname", out var nk) ? nk.GetString() ?? guestFallback : guestFallback;
                _jam.RegisterWebParticipant(nick);
                BroadcastJamSync();
                return nick;
            }
            else if (type == "jamAddTrack")
            {
                var track = JsonSerializer.Deserialize<JamTrack>(root.GetProperty("track").GetRawText(), JsonOpts);
                if (track != null)
                {
                    _jam.AddTrackToQueue(track.Title, track.Artist, track.Url, track.AddedBy, track.Platform);
                    BroadcastJamSync();
                }
            }
        }
        catch { }
        return currentParticipant;
    }

    private static async Task WriteResponseAsync(HttpListenerContext ctx, string contentType, string content)
    {
        byte[] data = Encoding.UTF8.GetBytes(content);
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = data.Length;
        await ctx.Response.OutputStream.WriteAsync(data);
        ctx.Response.Close();
    }

    private string BuildJamWebHtml(string lang = "ru")
    {
        bool en = AppStrings.IsEnglish(lang);
        string template = @"
<!doctype html>
<html lang=""__HTML_LANG__"">
<head>
<meta charset=""utf-8"" />
<meta name=""viewport"" content=""width=device-width,initial-scale=1"" />
<title>__TITLE__</title>
<style>
  :root { --c1:#7c5cff; --c2:#00d4ff; }
  * { box-sizing:border-box; }
  body { margin:0; font-family:'Segoe UI',system-ui,sans-serif; background:#090b12; color:#f4f6fb; min-height:100vh; display:flex; justify-content:center; padding:20px; }
  .box { width:100%; max-width:500px; background:radial-gradient(circle at 12% 0%, rgba(124,92,255,.26), transparent 48%), #121625; border:1px solid rgba(255,255,255,.14); border-radius:22px; padding:20px; align-self:flex-start; }
  .head { display:flex; align-items:center; justify-content:space-between; margin-bottom:14px; }
  h2 { margin:0; font-size:19px; display:flex; align-items:center; gap:8px; }
  .pill { font-size:11.5px; padding:4px 10px; border-radius:999px; background:rgba(255,255,255,.1); }
  .now { display:flex; gap:14px; align-items:center; padding:13px; background:rgba(255,255,255,.05); border:1px solid rgba(255,255,255,.09); border-radius:16px; }
  .now img { width:72px; height:72px; border-radius:12px; object-fit:cover; background:#1c2135; flex-shrink:0; }
  .meta { min-width:0; flex:1; }
  .plat { font-size:11px; color:var(--c2); font-weight:600; margin-bottom:3px; }
  .title { font-weight:700; font-size:16px; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
  .artist { color:#b2bad4; font-size:13px; margin-top:2px; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
  .pbar { height:4px; border-radius:99px; background:rgba(255,255,255,.12); margin-top:10px; overflow:hidden; }
  .pfill { height:100%; width:0%; background:linear-gradient(90deg,var(--c1),var(--c2)); transition:width .25s linear; }
  .times { display:flex; justify-content:space-between; font-size:11px; color:#8f98b8; margin-top:4px; }
  .lyrics { margin-top:12px; padding:11px 14px; border-radius:14px; background:rgba(0,0,0,.28); border:1px solid rgba(255,255,255,.08); text-align:center; min-height:48px; }
  .l-cur { font-size:14.5px; font-weight:600; color:#fff; }
  .l-next { font-size:12.5px; color:#8f98b8; margin-top:3px; }
  .open-btn { display:inline-block; margin-top:10px; text-decoration:none; color:#fff; background:rgba(255,255,255,.1); padding:6px 11px; border-radius:10px; font-size:12px; font-weight:600; }
  .form { margin-top:14px; display:flex; flex-direction:column; gap:8px; }
  input, button { width:100%; padding:10px 12px; border-radius:12px; border:1px solid rgba(255,255,255,.14); background:#171c2e; color:#fff; font-size:13.5px; outline:none; }
  button { background:linear-gradient(135deg,#7c5cff,#00c2ff); border:none; font-weight:600; cursor:pointer; }
  .q { margin-top:14px; display:flex; flex-direction:column; gap:6px; max-height:220px; overflow-y:auto; }
  .qi { padding:9px 11px; background:rgba(255,255,255,.05); border-radius:11px; font-size:12.5px; display:flex; justify-content:space-between; gap:8px; }
  .qi.cur { border:1px solid rgba(0,212,255,.45); background:rgba(124,92,255,.18); }
  .hidden { display:none; }
</style>
</head>
<body>
<div class=""box"">
  <div class=""head"">
    <h2>__HDR__</h2>
    <span class=""pill"" id=""roomBadge"">__ONLINE__</span>
  </div>
  <div class=""now"">
    <img id=""art"" alt="""" />
    <div class=""meta"">
      <div class=""plat"" id=""plat"">PulseOverlay</div>
      <div class=""title"" id=""title"">__LOADING__</div>
      <div class=""artist"" id=""artist""></div>
      <div class=""pbar""><div class=""pfill"" id=""pfill""></div></div>
      <div class=""times""><span id=""tCur"">0:00</span><span id=""tDur"">0:00</span></div>
      <a id=""openLink"" class=""open-btn hidden"" target=""_blank"" rel=""noopener"">__OPEN_TRACK__</a>
    </div>
  </div>
  <div class=""lyrics hidden"" id=""lyricsBox"">
    <div class=""l-cur"" id=""lCur""></div>
    <div class=""l-next"" id=""lNext""></div>
  </div>
  <div class=""form"">
    <input id=""name"" placeholder=""__PH_NAME__"" />
    <input id=""url"" placeholder=""__PH_URL__"" />
    <input id=""tTitle"" placeholder=""__PH_TITLE__"" />
    <button onclick=""addTrack()"">__ADD_BTN__</button>
  </div>
  <div class=""q"" id=""queue""></div>
</div>
<script>
  let state = { media: {}, jam: {}, lyrics: {}, syncAt: performance.now(), basePos: 0 };
  function fmt(s) { s=Math.max(0,Math.floor(s||0)); return Math.floor(s/60)+':'+String(s%60).padStart(2,'0'); }
  function applyState(d) {
    if (d.media) { state.media = d.media; state.basePos = d.media.positionSec || 0; state.syncAt = performance.now(); }
    if (d.jam) state.jam = d.jam;
    if (d.lyrics) state.lyrics = d.lyrics;
    const m = state.media, j = state.jam;
    document.getElementById('roomBadge').textContent = (j.roomCode ? j.roomCode + ' • ' : '') + (j.participantsCount || 1) + '__PPL__';
    document.getElementById('plat').textContent = m.platformLabel || 'PulseOverlay';
    document.getElementById('title').textContent = m.title || '__NOTHING__';
    document.getElementById('artist').textContent = m.artist || '';
    if (m.artworkDataUrl) document.getElementById('art').src = m.artworkDataUrl;
    const lnk = document.getElementById('openLink');
    const targetUrl = m.pageUrl || (m.title ? 'https://music.youtube.com/search?q=' + encodeURIComponent((m.artist||'') + ' ' + m.title) : '');
    if (targetUrl) { lnk.href = targetUrl; lnk.classList.remove('hidden'); } else lnk.classList.add('hidden');
    document.getElementById('queue').innerHTML = (j.queue || []).map((t, i) =>
      `<div class=""qi ${i===j.currentIndex?'cur':''}""><span>${i+1}. ${t.title}</span><span style=""opacity:.65"">${t.addedBy}</span></div>`
    ).join('');
  }
  function tick() {
    const m = state.media;
    let pos = state.basePos;
    if (m.isPlaying) pos += (performance.now() - state.syncAt) / 1000;
    const dur = m.durationSec || 0;
    if (dur > 0) pos = Math.min(pos, dur);
    document.getElementById('tCur').textContent = fmt(pos);
    document.getElementById('tDur').textContent = fmt(dur);
    document.getElementById('pfill').style.width = (dur > 0 ? (pos/dur)*100 : 0) + '%';
    const lines = state.lyrics?.lines || [];
    const lb = document.getElementById('lyricsBox');
    if (lines.length > 0 && m.hasTrack) {
      lb.classList.remove('hidden');
      const ms = pos * 1000;
      let idx = 0;
      for (let i=0;i<lines.length;i++) { if (ms >= lines[i].startMs) idx = i; else break; }
      document.getElementById('lCur').textContent = lines[idx]?.text || '';
      document.getElementById('lNext').textContent = lines[idx+1]?.text || '';
    } else lb.classList.add('hidden');
    requestAnimationFrame(tick);
  }
  function connectWs() {
    try {
      const proto = location.protocol === 'https:' ? 'wss://' : 'ws://';
      const ws = new WebSocket(proto + location.host + '/jam');
      ws.onopen = () => {
        const nick = document.getElementById('name').value.trim() || '__WEB_GUEST__';
        ws.send(JSON.stringify({ type:'jamJoin', nickname: nick }));
      };
      ws.onmessage = (ev) => { const d = JSON.parse(ev.data); if (d.type==='jamSync') applyState(d); };
      ws.onclose = () => setTimeout(connectWs, 3500);
    } catch {}
  }
  async function refresh() {
    try { const r = await fetch('/api/state'); applyState(await r.json()); } catch {}
  }
  async function addTrack() {
    const url = document.getElementById('url').value.trim();
    const title = document.getElementById('tTitle').value.trim();
    const name = document.getElementById('name').value.trim() || '__GUEST__';
    if (!url && !title) return;
    await fetch('/jam/add', { method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({ url, title, name }) });
    document.getElementById('url').value = '';
    document.getElementById('tTitle').value = '';
    refresh();
  }
  refresh();
  connectWs();
  setInterval(refresh, 2500);
  requestAnimationFrame(tick);
</script>
</body>
</html>
";
        return template
            .Replace("__HTML_LANG__", en ? "en" : "ru")
            .Replace("__TITLE__", en ? "PulseOverlay — Jam Room" : "PulseOverlay — Джем-комната")
            .Replace("__HDR__", en ? "🎧 Jam Room" : "🎧 Джем-комната")
            .Replace("__ONLINE__", en ? "Online" : "Онлайн")
            .Replace("__LOADING__", en ? "Loading..." : "Загрузка...")
            .Replace("__OPEN_TRACK__", en ? "Open track in browser ↗" : "Открыть трек у себя ↗")
            .Replace("__PH_NAME__", en ? "Your name" : "Твоё имя")
            .Replace("__PH_URL__", en ? "YouTube / YouTube Music / Yandex Music track URL" : "Ссылка на трек YouTube / YouTube Music / Яндекс Музыки")
            .Replace("__PH_TITLE__", en ? "Title (if no URL)" : "Название (если без ссылки)")
            .Replace("__ADD_BTN__", en ? "Add to shared queue" : "Добавить в общую очередь")
            .Replace("__PPL__", en ? " ppl" : " чел.")
            .Replace("__NOTHING__", en ? "Nothing playing" : "Ничего не играет")
            .Replace("__WEB_GUEST__", en ? "Web guest" : "Веб-гость")
            .Replace("__GUEST__", en ? "Guest" : "Гость");
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); _listener?.Close(); } catch { }
        foreach (var s in _sockets.Values)
            try { s.Dispose(); } catch { }
        IsRunning = false;
    }
}
