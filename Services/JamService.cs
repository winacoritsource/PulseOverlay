using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PulseOverlay.Services;

public sealed class JamTrack
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Url { get; set; } = "";
    public string AddedBy { get; set; } = "";
    public string Platform { get; set; } = "ytmusic";
}

public sealed class JamStateSnapshot
{
    public bool Active { get; set; }
    public string Role { get; set; } = "none"; // none | host | guest
    public string RoomCode { get; set; } = "";
    public string ShareUrl { get; set; } = "";
    public string PublicWebUrl { get; set; } = "";
    public string PublicWsUrl { get; set; } = "";
    public string TunnelStatus { get; set; } = "idle";
    public string TunnelText { get; set; } = "";
    public string RemoteUrl { get; set; } = "";
    public string ConnectionStatus { get; set; } = "idle";
    public int ParticipantsCount { get; set; }
    public List<string> Participants { get; set; } = new();
    public List<JamTrack> Queue { get; set; } = new();
    public int CurrentIndex { get; set; } = -1;
}

/// <summary>
/// Provides real-time collaborative "Jam Room" playback synchronization and shared queue
/// over WebSockets (both local/LAN host mode and remote WebSocket guest mode).
/// </summary>
public sealed class JamService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly object _sync = new();
    private readonly List<JamTrack> _queue = new();
    private readonly HashSet<string> _participants = new(StringComparer.OrdinalIgnoreCase);
    private ClientWebSocket? _guestSocket;
    private CancellationTokenSource? _guestCts;

    public string Role { get; private set; } = "none";
    public string RoomCode { get; private set; } = "";
    public string RemoteUrl { get; private set; } = "";
    public string ConnectionStatus { get; private set; } = "idle";
    public int CurrentIndex { get; private set; } = -1;
    private TunnelState _tunnel = new();

    public event Action<JamStateSnapshot>? JamChanged;
    public event Action<string, double, bool>? RemotePlaybackCommand;
    public event Action<JamTrack>? OpenTrackRequested;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public JamService(SettingsService settings)
    {
        _settings = settings;
    }

    public void SetTunnelState(TunnelState t)
    {
        _tunnel = t;
        JamChanged?.Invoke(GetSnapshot());
    }

    public JamStateSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return GetSnapshotLocked();
        }
    }

    private JamStateSnapshot GetSnapshotLocked()
    {
        int port = _settings.Current.BridgePort;
        string pubWeb = _tunnel.Active && !string.IsNullOrEmpty(_tunnel.PublicHttpUrl)
            ? $"{_tunnel.PublicHttpUrl}/jam?room={RoomCode}"
            : "";
        return new JamStateSnapshot
        {
            Active = Role != "none",
            Role = Role,
            RoomCode = RoomCode,
            ShareUrl = Role == "host" ? $"http://localhost:{port}/jam?room={RoomCode}" : "",
            PublicWebUrl = Role == "host" ? pubWeb : "",
            PublicWsUrl = Role == "host" ? _tunnel.PublicWsUrl : "",
            TunnelStatus = _tunnel.Status,
            TunnelText = _tunnel.StatusText,
            RemoteUrl = RemoteUrl,
            ConnectionStatus = ConnectionStatus,
            ParticipantsCount = Math.Max(Role == "none" ? 0 : 1, _participants.Count),
            Participants = _participants.ToList(),
            Queue = _queue.ToList(),
            CurrentIndex = CurrentIndex
        };
    }

    public void StartHostRoom()
    {
        DisconnectGuest();
        JamStateSnapshot snap;
        lock (_sync)
        {
            Role = "host";
            RoomCode = GenerateRoomCode();
            ConnectionStatus = "hosting";
            _participants.Clear();
            _participants.Add(_settings.Current.JamNickname);
            snap = GetSnapshotLocked();
        }
        JamChanged?.Invoke(snap);
    }

    public void StopRoom()
    {
        DisconnectGuest();
        JamStateSnapshot snap;
        lock (_sync)
        {
            Role = "none";
            RoomCode = "";
            RemoteUrl = "";
            ConnectionStatus = "idle";
            _participants.Clear();
            _queue.Clear();
            CurrentIndex = -1;
            snap = GetSnapshotLocked();
        }
        JamChanged?.Invoke(snap);
    }

    public void RegisterWebParticipant(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        JamStateSnapshot? snap = null;
        lock (_sync)
        {
            if (Role != "host") return;
            if (_participants.Add(name.Trim()))
                snap = GetSnapshotLocked();
        }
        if (snap != null) JamChanged?.Invoke(snap);
    }

    public void UnregisterWebParticipant(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        JamStateSnapshot? snap = null;
        lock (_sync)
        {
            if (Role != "host") return;
            if (_participants.Remove(name.Trim()))
                snap = GetSnapshotLocked();
        }
        if (snap != null) JamChanged?.Invoke(snap);
    }

    public void AddTrackToQueue(string title, string artist, string url, string addedBy, string platform = "ytmusic")
    {
        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(title)) return;
        if (Role == "none") StartHostRoom();

        var item = new JamTrack
        {
            Title = string.IsNullOrWhiteSpace(title) ? ExtractFriendlyUrlTitle(url, _settings.Current.Language) : title.Trim(),
            Artist = string.IsNullOrWhiteSpace(artist) ? "YouTube Music / URL" : artist.Trim(),
            Url = url.Trim(),
            AddedBy = string.IsNullOrWhiteSpace(addedBy) ? _settings.Current.JamNickname : addedBy.Trim(),
            Platform = platform
        };

        if (Role == "guest" && _guestSocket?.State == WebSocketState.Open)
        {
            _ = SendGuestMessageAsync(new { type = "jamAddTrack", track = item });
            return;
        }

        JamStateSnapshot snap;
        lock (_sync)
        {
            _queue.Add(item);
            if (CurrentIndex < 0) CurrentIndex = 0;
            snap = GetSnapshotLocked();
        }
        JamChanged?.Invoke(snap);
    }

    public void PlayQueueIndex(int idx)
    {
        JamTrack? track;
        JamStateSnapshot snap;
        lock (_sync)
        {
            if (idx < 0 || idx >= _queue.Count) return;
            CurrentIndex = idx;
            track = _queue[idx];
            snap = GetSnapshotLocked();
        }
        if (!string.IsNullOrWhiteSpace(track.Url))
            OpenTrackRequested?.Invoke(track);
        JamChanged?.Invoke(snap);
    }

    public void RemoveQueueIndex(int idx)
    {
        JamStateSnapshot snap;
        lock (_sync)
        {
            if (idx < 0 || idx >= _queue.Count) return;
            _queue.RemoveAt(idx);
            if (_queue.Count == 0) CurrentIndex = -1;
            else if (CurrentIndex >= _queue.Count) CurrentIndex = _queue.Count - 1;
            snap = GetSnapshotLocked();
        }
        JamChanged?.Invoke(snap);
    }

    public async Task ConnectAsGuestAsync(string rawInput)
    {
        DisconnectGuest();
        if (string.IsNullOrWhiteSpace(rawInput)) return;

        string normalized = rawInput.Trim();
        if (normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            normalized = "wss://" + normalized["https://".Length..];
        else if (normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            normalized = "ws://" + normalized["http://".Length..];

        if (Uri.TryCreate(normalized, UriKind.Absolute, out var parsed) && !parsed.AbsolutePath.Contains("jam", StringComparison.OrdinalIgnoreCase))
        {
            var b = new UriBuilder(parsed) { Path = "/jam", Query = "" };
            normalized = b.Uri.ToString();
        }
        else if (Uri.TryCreate(normalized, UriKind.Absolute, out var parsedJam) && !string.IsNullOrEmpty(parsedJam.Query))
        {
            var b = new UriBuilder(parsedJam) { Query = "" };
            normalized = b.Uri.ToString();
        }

        Role = "guest";
        RemoteUrl = normalized;
        ConnectionStatus = "connecting";
        _settings.Patch(s => s.JamRemoteUrl = RemoteUrl, notify: false);
        JamChanged?.Invoke(GetSnapshot());

        _guestCts = new CancellationTokenSource();
        var ct = _guestCts.Token;

        try
        {
            _guestSocket = new ClientWebSocket();
            await _guestSocket.ConnectAsync(new Uri(RemoteUrl), ct);
            ConnectionStatus = "connected";
            await SendGuestMessageAsync(new { type = "jamJoin", nickname = _settings.Current.JamNickname });
            JamChanged?.Invoke(GetSnapshot());

            var buffer = new byte[16 * 1024];
            while (!ct.IsCancellationRequested && _guestSocket.State == WebSocketState.Open)
            {
                var res = await _guestSocket.ReceiveAsync(buffer, ct);
                if (res.MessageType == WebSocketMessageType.Close) break;
                string json = Encoding.UTF8.GetString(buffer, 0, res.Count);
                HandleGuestPacket(json);
            }
        }
        catch
        {
            ConnectionStatus = "error";
        }
        finally
        {
            JamChanged?.Invoke(GetSnapshot());
        }
    }

    private void HandleGuestPacket(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            if (type == "jamSync")
            {
                if (root.TryGetProperty("jam", out var j))
                {
                    var snap = JsonSerializer.Deserialize<JamStateSnapshot>(j.GetRawText(), JsonOpts);
                    if (snap != null)
                    {
                        lock (_sync)
                        {
                            _queue.Clear();
                            _queue.AddRange(snap.Queue ?? new List<JamTrack>());
                            _participants.Clear();
                            foreach (var p in (snap.Participants ?? new List<string>())) _participants.Add(p);
                            CurrentIndex = snap.CurrentIndex;
                            RoomCode = snap.RoomCode;
                        }
                    }
                }
                if (root.TryGetProperty("media", out var m))
                {
                    string url = m.TryGetProperty("pageUrl", out var pu) ? pu.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(url) && m.TryGetProperty("url", out var u))
                        url = u.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        string tTitle = m.TryGetProperty("title", out var tt) ? tt.GetString() ?? "" : "";
                        string tArtist = m.TryGetProperty("artist", out var ta) ? ta.GetString() ?? "" : "";
                        if (!string.IsNullOrWhiteSpace(tTitle))
                            url = $"https://music.youtube.com/search?q={Uri.EscapeDataString($"{tArtist} {tTitle}".Trim())}";
                    }
                    double pos = m.TryGetProperty("positionSec", out var ps) ? ps.GetDouble() : 0;
                    bool playing = m.TryGetProperty("isPlaying", out var pl) && pl.GetBoolean();
                    if (!string.IsNullOrWhiteSpace(url))
                        RemotePlaybackCommand?.Invoke(url, pos, playing);
                }
                JamChanged?.Invoke(GetSnapshot());
            }
        }
        catch { }
    }

    private async Task SendGuestMessageAsync(object payload)
    {
        if (_guestSocket?.State != WebSocketState.Open) return;
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
            await _guestSocket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch { }
    }

    private void DisconnectGuest()
    {
        try { _guestCts?.Cancel(); } catch { }
        try { _guestSocket?.Dispose(); } catch { }
        _guestCts = null;
        _guestSocket = null;
    }

    private static string GenerateRoomCode()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var r = Random.Shared;
        return new string(Enumerable.Range(0, 6).Select(_ => chars[r.Next(chars.Length)]).ToArray());
    }

    private static string ExtractFriendlyUrlTitle(string url, string? lang = null)
    {
        if (url.Contains("playlist", StringComparison.OrdinalIgnoreCase)) return AppStrings.T(lang, "Плейлист YouTube Music", "YouTube Music Playlist");
        if (url.Contains("music.youtube.com", StringComparison.OrdinalIgnoreCase)) return AppStrings.T(lang, "Трек YouTube Music", "YouTube Music Track");
        if (url.Contains("music.yandex", StringComparison.OrdinalIgnoreCase)) return AppStrings.T(lang, "Трек Яндекс Музыки", "Yandex Music Track");
        return url.Length > 42 ? url[..42] + "…" : url;
    }

    public void Dispose() => DisconnectGuest();
}
