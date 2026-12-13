using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using PulseOverlay.Services;

namespace PulseOverlay;

public sealed class OverlayForm : Form
{
    private static readonly Color KeyColor = Color.FromArgb(1, 1, 2);

    private readonly Dictionary<int, string> _hotkeyActions = new();
    private readonly List<string> _failedHotkeys = new();
    private int _nextHotkeyId = 1001;

    private readonly SettingsService _settings;
    private readonly AudioMeterService _audio;
    private readonly ShazamService _shazam;
    private readonly MediaBridgeService _media;
    private readonly LyricsService _lyrics;
    private readonly JamService _jam;
    private readonly LocalServerService _server;
    private readonly TunnelService _tunnel;
    private EmbeddedPlayerForm? _embeddedPlayer;

    private readonly WebView2 _webView;
    private CoreWebView2Environment? _overlayEnv;
    private readonly System.Windows.Forms.Timer _fastTimer;
    private readonly System.Windows.Forms.Timer _mediaTimer;

    private NotifyIcon? _trayIcon;
    private ToolStripMenuItem? _miVisible;
    private ToolStripMenuItem? _miSettings;
    private ToolStripMenuItem? _miDrawer;
    private ToolStripMenuItem? _miEmbedded;
    private ToolStripMenuItem? _miGameMode;
    private ToolStripMenuItem? _miLyrics;
    private ToolStripMenuItem? _miPin;
    private ToolStripMenuItem? _miShazam;
    private ToolStripMenuItem? _miExit;

    private string Lang => _settings.Current.Language;
    private string T(string ru, string en) => AppStrings.T(Lang, ru, en);

    private bool _webReady;
    private string _lastTrackKey = "";
    private CancellationTokenSource? _lyricsCts;

    private List<Rectangle> _hitRects = new();
    private Rectangle _overlayCardClientRect = Rectangle.Empty;
    private bool _modalOpen;
    private bool _hoveringCard;
    private bool _isDragging;
    private bool _lastClickThrough = true;
    private double _lastAppliedOpacity = -1;
    private bool _lastNoActivate = true;
    private DateTime _hoverHitStickyUntilUtc = DateTime.MinValue;
    private DateTime _lastOpacityAppliedUtc = DateTime.MinValue;
    private bool _inFastTick;
    private int _mediaPollRunning;
    private bool _exitingApp;
    private DateTime _lastAudioPush = DateTime.MinValue;
    private DateTime _lastVolCheck = DateTime.MinValue;
    private int _lastVolPercent = -1;
    private bool _lastVolMuted;
    private string _lastVolTarget = "";
    private DateTime _lastJamSync = DateTime.MinValue;
    private string _lastSyncedJamUrl = "";
    private string _lastMediaSig = "";
    private DateTime _lastMediaPushUtc = DateTime.MinValue;
    private double _lastPushedPosSec;
    private bool _lastPushedPlaying;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public OverlayForm(
        SettingsService settings,
        AudioMeterService audio,
        ShazamService shazam,
        MediaBridgeService media,
        LyricsService lyrics,
        JamService jam,
        LocalServerService server,
        TunnelService tunnel)
    {
        _settings = settings;
        _audio = audio;
        _shazam = shazam;
        _media = media;
        _lyrics = lyrics;
        _jam = jam;
        _server = server;
        _tunnel = tunnel;

        Text = "PulseOverlay";
        var appIcon = NativeInterop.LoadAppIcon();
        if (appIcon != null) Icon = appIcon;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = KeyColor;
        TransparencyKey = KeyColor;
        TopMost = _settings.Current.TopMost;

        ApplyMonitorBounds();

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            BackColor = KeyColor
        };
        Controls.Add(_webView);

        _settings.SettingsChanged += OnSettingsChanged;
        _media.StateUpdated += OnMediaStateUpdated;
        _media.BrowserCommandRequested += OnBrowserCommandRequested;
        _lyrics.NativeLyricsArrived += OnNativeLyricsArrived;
        _jam.JamChanged += OnJamChanged;
        _jam.OpenTrackRequested += OnJamOpenTrackRequested;
        _jam.RemotePlaybackCommand += OnJamRemotePlayback;
        _tunnel.StateChanged += t => _jam.SetTunnelState(t);

        _fastTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _fastTimer.Tick += OnFastTick;

        _mediaTimer = new System.Windows.Forms.Timer { Interval = 200 };
        _mediaTimer.Tick += (_, _) =>
        {
            if (Interlocked.CompareExchange(ref _mediaPollRunning, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                try { await _media.PollOnceAsync(); }
                catch { }
                finally { Interlocked.Exchange(ref _mediaPollRunning, 0); }
            });
        };

        SetupTray();
        _ = InitAllAsync();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeInterop.WS_EX_LAYERED
                       | NativeInterop.WS_EX_TRANSPARENT
                       | NativeInterop.WS_EX_TOOLWINDOW
                       | NativeInterop.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeInterop.ApplyOverlayStyle(Handle, KeyColor, _settings.Current.IdleOpacity, clickThrough: true);
        RegisterGlobalHotkeys();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterGlobalHotkeys();
        base.OnHandleDestroyed(e);
    }

    public void ExitApplication()
    {
        if (_exitingApp) return;
        _exitingApp = true;

        try { Visible = false; Hide(); } catch { }
        try { _fastTimer.Stop(); } catch { }
        try { _mediaTimer.Stop(); } catch { }
        try { UnregisterGlobalHotkeys(); } catch { }
        try { CleanupTrayIcon(); } catch { }
        try { _embeddedPlayer?.ForceCloseForExit(); } catch { }
        try { _tunnel.Stop(); } catch { }
        try { _server.Dispose(); } catch { }

        // Failsafe watchdog so WebView2 COM threads can never keep the process alive as a zombie
        _ = Task.Run(async () =>
        {
            await Task.Delay(1200);
            Environment.Exit(0);
        });

        try { Close(); } catch { }
        try { Application.ExitThread(); } catch { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        try { Visible = false; Hide(); } catch { }
        try { UnregisterGlobalHotkeys(); } catch { }
        try { _lyrics.NativeLyricsArrived -= OnNativeLyricsArrived; } catch { }
        try { _fastTimer.Stop(); } catch { }
        try { _mediaTimer.Stop(); } catch { }
        try { _tunnel.Stop(); } catch { }
        try { _embeddedPlayer?.ForceCloseForExit(); } catch { }
        try { _embeddedPlayer?.Dispose(); } catch { }
        try { CleanupTrayIcon(); } catch { }
        try { base.OnFormClosing(e); } catch { }
        if (!_exitingApp && e.CloseReason == CloseReason.ApplicationExitCall)
        {
            _exitingApp = true;
            _ = Task.Run(async () => { await Task.Delay(1000); Environment.Exit(0); });
        }
    }

    public void CleanupTrayIcon()
    {
        if (_trayIcon != null)
        {
            try
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            catch { }
            _trayIcon = null;
        }
    }

    public void ShowAndHighlight()
    {
        ToggleVisibility(true);
        PostToWeb(new { type = "uiCommand", action = "toast", text = T("PulseOverlay уже активен", "PulseOverlay is already running") });
    }

    private void ApplyMonitorBounds()
    {
        var screens = Screen.AllScreens;
        int idx = Math.Clamp(_settings.Current.MonitorIndex, 0, Math.Max(0, screens.Length - 1));
        var target = screens.Length > 0
            ? screens[idx].WorkingArea
            : (Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1040));
        Bounds = target;
    }

    private async Task InitAllAsync()
    {
        Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "00000000");
        string userData = Path.Combine(_settings.SettingsDir, "OverlayWebView");
        Directory.CreateDirectory(userData);

        var env = await CoreWebView2Environment.CreateAsync(null, userData);
        _overlayEnv = env;
        env.ProcessInfosChanged += (_, _) => SyncOverlayWebViewProcesses();
        await _webView.EnsureCoreWebView2Async(env);
        SyncOverlayWebViewProcesses();
        _webView.DefaultBackgroundColor = Color.Transparent;

        var wvSettings = _webView.CoreWebView2.Settings;
        wvSettings.AreDefaultContextMenusEnabled = false;
        wvSettings.AreDevToolsEnabled = true;
        wvSettings.IsStatusBarEnabled = false;
        wvSettings.IsZoomControlEnabled = false;

        string uiDir = Path.Combine(AppContext.BaseDirectory, "ui");
        if (!Directory.Exists(uiDir))
            uiDir = Path.Combine(Directory.GetCurrentDirectory(), "ui");

        _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "pulse.local",
            uiDir,
            CoreWebView2HostResourceAccessKind.Allow);

        _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
        _webView.CoreWebView2.Navigate("https://pulse.local/index.html");

        await _media.InitializeAsync();
        _server.Start();
        _fastTimer.Start();
        _mediaTimer.Start();
        await _media.PollOnceAsync();
    }

    private void OnFastTick(object? sender, EventArgs e)
    {
        if (_inFastTick || IsDisposed) return;
        _inFastTick = true;
        try
        {
            var snapCur = _settings.GetSnapshot();
            if (!Visible && !snapCur.Visible) return;

            // 1. Update selective click-through with hysteresis so CSS spring transitions never flicker hover
            bool altHeld = NativeInterop.IsAltPressed();
            bool inRect = false;
            int pad = (_hoveringCard || !_lastClickThrough) ? 12 : 0;
            var hitRects = _hitRects;

            if (NativeInterop.GetCursorPos(out var pt))
            {
                Point client = PointToClient(new Point(pt.X, pt.Y));
                foreach (var r in hitRects)
                {
                    var testRect = pad > 0 ? Rectangle.Inflate(r, pad, pad) : r;
                    if (testRect.Contains(client))
                    {
                        inRect = true;
                        break;
                    }
                }
            }

            if (inRect)
                _hoverHitStickyUntilUtc = DateTime.UtcNow.AddMilliseconds(240);

            bool gameLocked = snapCur.ClickThroughGameMode && !altHeld && !_modalOpen && !_isDragging;
            bool stickyHover = !gameLocked && _hoveringCard && DateTime.UtcNow < _hoverHitStickyUntilUtc;
            bool shouldClickThrough = !_isDragging && (gameLocked || (!inRect && !stickyHover));

            double targetOpacity = (_hoveringCard || _modalOpen || _isDragging || snapCur.PinExpanded)
                ? snapCur.HoverOpacity
                : snapCur.IdleOpacity;

            bool wantNoActivate = !_modalOpen && !_isDragging;
            bool styleChanged = shouldClickThrough != _lastClickThrough || wantNoActivate != _lastNoActivate;
            bool opacityChanged = _lastAppliedOpacity < 0 ||
                (Math.Abs(targetOpacity - _lastAppliedOpacity) > 0.02 &&
                 (DateTime.UtcNow - _lastOpacityAppliedUtc).TotalMilliseconds >= 130);

            if (styleChanged || opacityChanged)
            {
                _lastClickThrough = shouldClickThrough;
                _lastNoActivate = wantNoActivate;

                if (IsHandleCreated)
                {
                    if (styleChanged)
                    {
                        int ex = NativeInterop.GetWindowLong(Handle, NativeInterop.GWL_EXSTYLE);
                        int next = ex | NativeInterop.WS_EX_LAYERED | NativeInterop.WS_EX_TOOLWINDOW;
                        if (shouldClickThrough) next |= NativeInterop.WS_EX_TRANSPARENT;
                        else next &= ~NativeInterop.WS_EX_TRANSPARENT;

                        if (wantNoActivate) next |= NativeInterop.WS_EX_NOACTIVATE;
                        else next &= ~NativeInterop.WS_EX_NOACTIVATE;

                        if (next != ex)
                            NativeInterop.SetWindowLong(Handle, NativeInterop.GWL_EXSTYLE, next);
                    }

                    if (opacityChanged)
                    {
                        _lastAppliedOpacity = targetOpacity;
                        _lastOpacityAppliedUtc = DateTime.UtcNow;
                        byte alpha = (byte)Math.Clamp((int)Math.Round(targetOpacity * 255.0), 35, 255);
                        NativeInterop.SetLayeredWindowAttributes(Handle, NativeInterop.ToWin32Color(KeyColor), alpha,
                            NativeInterop.LWA_COLORKEY | NativeInterop.LWA_ALPHA);
                    }
                }
            }

            // 2. Push WASAPI audio energy & 20-band FFT spectrum at TargetFps (isolated to active music player)
            if (_webReady && snapCur.VisualizerStyle != "off")
            {
                double minMs = 1000.0 / Math.Max(15, snapCur.TargetFps);
                var now = DateTime.UtcNow;
                if ((now - _lastAudioPush).TotalMilliseconds >= minMs)
                {
                    _lastAudioPush = now;
                    var latest = _media.Latest;
                    var (peak, left, right, beat, bands) = _audio.Sample(
                        snapCur.VisualizerSensitivity,
                        latest.HasTrack && latest.IsPlaying,
                        latest.SourceId,
                        latest.Platform,
                        snapCur.IgnoredSources);
                    PostToWeb(new { type = "audio", peak, left, right, beat, bands });
                }
            }

            // 3. Sync player/system volume changes to UI (~3Hz)
            if (_webReady && (DateTime.UtcNow - _lastVolCheck).TotalMilliseconds >= 350)
            {
                _lastVolCheck = DateTime.UtcNow;
                var (vp, vm, vt) = GetScopedVolumeState();
                if (vp != _lastVolPercent || vm != _lastVolMuted || !string.Equals(vt, _lastVolTarget, StringComparison.Ordinal))
                {
                    _lastVolPercent = vp;
                    _lastVolMuted = vm;
                    _lastVolTarget = vt;
                    PostToWeb(new { type = "volume", percent = vp, muted = vm, target = vt, osd = false });
                    if (_embeddedPlayer != null && !_embeddedPlayer.IsDisposed && _embeddedPlayer.Visible)
                        _embeddedPlayer.SyncVolume(vp, vm);
                }
            }

            // 4. Periodically sync Jam Room guests if hosting
            if (_jam.Role == "host" && (DateTime.UtcNow - _lastJamSync).TotalSeconds >= 2.0)
            {
                _lastJamSync = DateTime.UtcNow;
                _server.BroadcastJamSync();
            }
        }
        catch { }
        finally
        {
            _inFastTick = false;
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";

            switch (type)
            {
                case "ready":
                    _webReady = true;
                    SendInitPayload();
                    _lastMediaSig = "";
                    OnMediaStateUpdated(_media.Latest);
                    OnJamChanged(_jam.GetSnapshot());
                    break;

                case "shazamRecognize":
                    _ = RunShazamAsync();
                    break;

                case "eqChanged":
                    if (root.TryGetProperty("eq", out var eqEl))
                    {
                        _settings.Patch(s =>
                        {
                            if (eqEl.TryGetProperty("enabled", out var en)) s.EqEnabled = en.GetBoolean();
                            if (eqEl.TryGetProperty("preset", out var pr)) s.EqPreset = pr.GetString() ?? "flat";
                            if (eqEl.TryGetProperty("preampDb", out var pa)) s.EqPreampDb = pa.GetDouble();
                            if (eqEl.TryGetProperty("gains", out var ga) && ga.ValueKind == JsonValueKind.Array)
                            {
                                var arr = new double[5];
                                int i = 0;
                                foreach (var item in ga.EnumerateArray())
                                    if (i < 5) arr[i++] = item.GetDouble();
                                s.EqGains = arr;
                            }
                        }, notify: false);
                        _server.BroadcastEqSettings();
                        _embeddedPlayer?.ApplyEq(_settings.Current);
                    }
                    break;

                case "lyricsAction":
                    _ = HandleLyricsActionAsync(root);
                    break;

                case "hitRegions":
                    {
                        var rects = new List<Rectangle>();
                        if (root.TryGetProperty("rects", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in arr.EnumerateArray())
                            {
                                int x = el.TryGetProperty("x", out var xv) ? (int)Math.Floor(xv.GetDouble()) : 0;
                                int y = el.TryGetProperty("y", out var yv) ? (int)Math.Floor(yv.GetDouble()) : 0;
                                int w = el.TryGetProperty("w", out var wv) ? (int)Math.Ceiling(wv.GetDouble()) : 0;
                                int h = el.TryGetProperty("h", out var hv) ? (int)Math.Ceiling(hv.GetDouble()) : 0;
                                if (w > 0 && h > 0) rects.Add(new Rectangle(x, y, w, h));
                            }
                        }
                        _hitRects = rects;
                        if (root.TryGetProperty("cardRect", out var cr) && cr.ValueKind == JsonValueKind.Object)
                        {
                            int cx = cr.TryGetProperty("x", out var cxv) ? (int)Math.Floor(cxv.GetDouble()) : 0;
                            int cy = cr.TryGetProperty("y", out var cyv) ? (int)Math.Floor(cyv.GetDouble()) : 0;
                            int cw = cr.TryGetProperty("w", out var cwv) ? (int)Math.Ceiling(cwv.GetDouble()) : 0;
                            int ch = cr.TryGetProperty("h", out var chv) ? (int)Math.Ceiling(chv.GetDouble()) : 0;
                            if (cw > 20 && ch > 20) _overlayCardClientRect = new Rectangle(cx, cy, cw, ch);
                        }
                        bool wasModal = _modalOpen;
                        _modalOpen = root.TryGetProperty("modalOpen", out var mo) && mo.GetBoolean();
                        _hoveringCard = root.TryGetProperty("hoveringCard", out var hc) && hc.GetBoolean();
                        _isDragging = root.TryGetProperty("isDragging", out var idg) && idg.GetBoolean();
                        if (_modalOpen && !wasModal && IsHandleCreated)
                        {
                            int ex = NativeInterop.GetWindowLong(Handle, NativeInterop.GWL_EXSTYLE);
                            int next = (ex | NativeInterop.WS_EX_LAYERED | NativeInterop.WS_EX_TOOLWINDOW) & ~(NativeInterop.WS_EX_TRANSPARENT | NativeInterop.WS_EX_NOACTIVATE);
                            if (next != ex) NativeInterop.SetWindowLong(Handle, NativeInterop.GWL_EXSTYLE, next);
                            _lastClickThrough = false;
                            _lastNoActivate = false;
                            try { Activate(); } catch { }
                        }
                    }
                    break;

                case "mediaCmd":
                    HandleMediaCommand(root);
                    break;

                case "adjustVolume":
                    {
                        bool showOsd = !root.TryGetProperty("osd", out var osdEl) || osdEl.GetBoolean();
                        var cur = _settings.Current;
                        var src = _media.Latest;
                        var vol = root.TryGetProperty("percent", out var pv)
                            ? _audio.SetScopedVolume(pv.GetInt32(), cur.VolumeScope, src.SourceId, src.Platform, cur.IgnoredSources, lang: cur.Language)
                            : _audio.AdjustScopedVolume(root.TryGetProperty("delta", out var dv) ? dv.GetInt32() : 0, cur.VolumeScope, src.SourceId, src.Platform, cur.IgnoredSources, lang: cur.Language);
                        ApplyVolumeResult(vol, showOsd);
                    }
                    break;

                case "toggleMute":
                    {
                        var cur = _settings.Current;
                        var src = _media.Latest;
                        var vol = _audio.ToggleScopedMute(cur.VolumeScope, src.SourceId, src.Platform, cur.IgnoredSources, lang: cur.Language);
                        ApplyVolumeResult(vol, showOsd: true);
                    }
                    break;

                case "saveSettings":
                    if (root.TryGetProperty("settings", out var sEl))
                    {
                        var updated = _settings.DeserializePatch(sEl.GetRawText());
                        if (updated != null)
                        {
                            bool monChanged = updated.MonitorIndex != _settings.Current.MonitorIndex;
                            _settings.Update(updated, notify: false);
                            if (monChanged) ApplyMonitorBounds();
                            if (TopMost != updated.TopMost) TopMost = updated.TopMost;
                            RegisterGlobalHotkeys();
                            SyncTrayChecks();
                            SendInitPayload();
                            _server.BroadcastEqSettings();
                            _embeddedPlayer?.ApplyEq(updated);
                            _embeddedPlayer?.ApplySettings(updated);
                            _ = _media.PollOnceAsync();
                        }
                    }
                    break;

                case "resetSettings":
                    _settings.ResetToDefaults();
                    ApplyMonitorBounds();
                    TopMost = _settings.Current.TopMost;
                    RegisterGlobalHotkeys();
                    SyncTrayChecks();
                    SendInitPayload();
                    _server.BroadcastEqSettings();
                    _embeddedPlayer?.ApplyEq(_settings.Current);
                    _embeddedPlayer?.ApplySettings(_settings.Current);
                    _ = _media.PollOnceAsync();
                    break;

                case "openEmbeddedPlayer":
                    {
                        string url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                        string platform = root.TryGetProperty("platform", out var pl) ? pl.GetString() ?? "" : "";
                        bool forceHome = root.TryGetProperty("forceHome", out var fh) && fh.GetBoolean();
                        bool explicitNav = root.TryGetProperty("explicitNavigate", out var en) && en.GetBoolean();
                        OpenEmbeddedPlayer(url, platform, forceHome, explicitNav);
                    }
                    break;

                case "jamCmd":
                    HandleJamCommand(root);
                    break;

                case "copyText":
                    {
                        string txt = root.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                        if (!string.IsNullOrEmpty(txt))
                        {
                            try { Clipboard.SetText(txt); } catch { }
                        }
                    }
                    break;

                case "openUrl":
                    {
                        string url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                        {
                            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
                        }
                    }
                    break;

                case "hideOverlay":
                    ToggleVisibility(false);
                    break;

                case "quit":
                    ExitApplication();
                    break;
            }
        }
        catch { }
    }

    private async void HandleMediaCommand(JsonElement root)
    {
        string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
        switch (action)
        {
            case "playPause":
                await _media.PlayPauseAsync();
                break;
            case "next":
                await _media.NextAsync();
                break;
            case "prev":
                await _media.PreviousAsync();
                break;
            case "seek":
                if (root.TryGetProperty("value", out var sv))
                    await _media.SeekAsync(sv.GetDouble());
                break;
            case "selectSource":
                if (root.TryGetProperty("value", out var src))
                {
                    _media.SelectSource(src.GetString() ?? "auto");
                    await _media.PollOnceAsync();
                }
                break;
            case "playQueueIndex":
                if (root.TryGetProperty("value", out var qv))
                    _media.PlayQueueIndex(qv.GetInt32());
                break;
        }
        await Task.Delay(120);
        await _media.PollOnceAsync();
    }

    private void HandleJamCommand(JsonElement root)
    {
        string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
        switch (action)
        {
            case "host":
                _jam.StartHostRoom();
                _server.BroadcastJamSync();
                break;
            case "stop":
                _tunnel.Stop();
                _jam.StopRoom();
                _lastSyncedJamUrl = "";
                break;
            case "startTunnel":
                {
                    if (_jam.Role != "host") _jam.StartHostRoom();
                    string prov = root.TryGetProperty("provider", out var pr) ? pr.GetString() ?? "cloudflared" : "cloudflared";
                    _ = _tunnel.StartAsync(_settings.Current.BridgePort, prov, _settings.Current);
                }
                break;
            case "stopTunnel":
                _tunnel.Stop();
                break;
            case "join":
                {
                    string url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                    _ = _jam.ConnectAsGuestAsync(url);
                }
                break;
            case "addTrack":
                {
                    string title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    string artist = root.TryGetProperty("artist", out var ar) ? ar.GetString() ?? "" : "";
                    string url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                    _jam.AddTrackToQueue(title, artist, url, _settings.Current.JamNickname);
                    _server.BroadcastJamSync();
                }
                break;
            case "playIndex":
                if (root.TryGetProperty("index", out var idx))
                {
                    _jam.PlayQueueIndex(idx.GetInt32());
                    _server.BroadcastJamSync();
                }
                break;
            case "removeIndex":
                if (root.TryGetProperty("index", out var ridx))
                {
                    _jam.RemoveQueueIndex(ridx.GetInt32());
                    _server.BroadcastJamSync();
                }
                break;
        }
    }

    private Rectangle GetOverlayCardScreenBounds()
    {
        if (IsDisposed || !IsHandleCreated) return Rectangle.Empty;
        if (_overlayCardClientRect.Width > 20 && _overlayCardClientRect.Height > 20)
        {
            Point screenLoc = PointToScreen(_overlayCardClientRect.Location);
            return new Rectangle(screenLoc, _overlayCardClientRect.Size);
        }
        return new Rectangle(Bounds.Left + Bounds.Width / 2 - 160, Bounds.Top + 16, 320, 62);
    }

    private bool IsPointerOrFocusOnOverlay()
    {
        if (IsDisposed || !IsHandleCreated) return false;
        IntPtr fg = NativeInterop.GetForegroundWindow();
        if (fg == Handle || NativeInterop.IsChild(Handle, fg))
            return true;
        if (_hoveringCard || _modalOpen || _isDragging)
            return true;
        if (NativeInterop.GetCursorPos(out var pt))
        {
            Point client = PointToClient(new Point(pt.X, pt.Y));
            foreach (var r in _hitRects)
            {
                if (Rectangle.Inflate(r, 12, 12).Contains(client))
                    return true;
            }
        }
        return false;
    }

    private void OpenEmbeddedPlayer(string url = "", string platform = "", bool forceHome = false, bool explicitNavigate = false)
    {
        bool created = _embeddedPlayer == null || _embeddedPlayer.IsDisposed;
        if (created)
            _embeddedPlayer = new EmbeddedPlayerForm(_media, _lyrics, _audio, _settings, GetOverlayCardScreenBounds, IsPointerOrFocusOnOverlay);

        if (!string.IsNullOrWhiteSpace(platform))
            _embeddedPlayer!.OpenPlatform(platform, url, forceHome);
        else if (explicitNavigate && !string.IsNullOrWhiteSpace(url))
            _embeddedPlayer!.NavigateTo(url);
        else if (created && !string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(_settings.Current.HubLastUrl))
            _embeddedPlayer!.NavigateTo(url);

        _embeddedPlayer!.EnsureExpanded();
        if (!_embeddedPlayer.Visible)
            _embeddedPlayer.Show();
        _embeddedPlayer.TopMost = _settings.Current.HubTopMost;
        _embeddedPlayer.Activate();
    }

    private void OnBrowserCommandRequested(string tabId, string action, object? value)
    {
        if (tabId == "embedded-hub" && _embeddedPlayer != null && !_embeddedPlayer.IsDisposed)
            _embeddedPlayer.ExecuteCommand(action, value);
        else
            _server.SendCommandToTab(tabId, action, value);
    }

    private void OnJamOpenTrackRequested(JamTrack track)
    {
        BeginInvoke(() => OpenEmbeddedPlayer(track.Url, explicitNavigate: true));
    }

    private void OnJamRemotePlayback(string url, double positionSec, bool isPlaying)
    {
        BeginInvoke(() =>
        {
            if (string.IsNullOrWhiteSpace(url) || url == _lastSyncedJamUrl) return;
            _lastSyncedJamUrl = url;
            if (_embeddedPlayer == null || _embeddedPlayer.IsDisposed)
                OpenEmbeddedPlayer(url, explicitNavigate: true);
            else
                _embeddedPlayer.NavigateTo(url);
        });
    }

    private void OnNativeLyricsArrived(LyricsPayload payload)
    {
        BeginInvoke(() =>
        {
            var cur = _media.Latest;
            if (!cur.HasTrack) return;

            string normCur = $"{cur.Artist.Trim().ToLowerInvariant()}::{cur.Title.Trim().ToLowerInvariant()}";
            bool exact = !string.IsNullOrWhiteSpace(_lastTrackKey) && payload.TrackKey == _lastTrackKey;
            bool normMatch = payload.TrackKey == normCur;
            if (!exact && !normMatch) return;

            var pushed = exact ? payload : new LyricsPayload
            {
                TrackKey = cur.TrackKey,
                Source = payload.Source,
                Synced = payload.Synced,
                Instrumental = payload.Instrumental,
                Lines = payload.Lines
            };
            _server.UpdateCurrentLyrics(pushed);
            PostToWeb(new { type = "lyrics", lyrics = pushed });
        });
    }

    private void OnSettingsChanged(OverlaySettings s)
    {
        BeginInvoke(() =>
        {
            _embeddedPlayer?.ApplySettings(s);
            SyncTrayChecks();
            SendInitPayload();
        });
    }

    private void OnJamChanged(JamStateSnapshot snap)
    {
        BeginInvoke(() => PostToWeb(new { type = "jam", jam = snap }));
    }

    private void OnMediaStateUpdated(MediaStateSnapshot snap)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => OnMediaStateUpdated(snap));
            return;
        }

        bool extConn = _media.HasActiveBrowserExtension || _server.HasLiveExtensionBridge;
        int artHash = string.IsNullOrEmpty(snap.ArtworkDataUrl) ? 0 : snap.ArtworkDataUrl.GetHashCode();
        string sig = $"{snap.HasTrack}|{snap.TrackKey}|{snap.IsPlaying}|{snap.DurationSec:F1}|{snap.PlatformLabel}|{snap.PlaylistTitle}|{snap.Queue.Count}|{snap.Sources.Count}|{snap.ArtworkDataUrl.Length}:{artHash}|{extConn}|{_server.ConnectedExtensionBrowser}";
        var now = DateTime.UtcNow;
        double elapsedSincePush = (now - _lastMediaPushUtc).TotalSeconds;
        double expectedPos = _lastPushedPosSec + (_lastPushedPlaying ? elapsedSincePush : 0);
        bool jumped = Math.Abs(snap.PositionSec - expectedPos) > 1.25;
        bool reachedEnd = snap.DurationSec > 2 && snap.PositionSec >= snap.DurationSec - 0.5 && _lastPushedPosSec < snap.DurationSec - 0.5;

        if (sig != _lastMediaSig || jumped || reachedEnd || elapsedSincePush >= 1.5)
        {
            _lastMediaSig = sig;
            _lastMediaPushUtc = now;
            _lastPushedPosSec = snap.PositionSec;
            _lastPushedPlaying = snap.IsPlaying;

            PostToWeb(new
            {
                type = "media",
                media = snap,
                extensionConnected = extConn,
                extensionBrowser = _server.ConnectedExtensionBrowser,
                embeddedConnected = _media.HasEmbeddedFeed
            });
        }

        if (snap.HasTrack && snap.TrackKey != _lastTrackKey)
        {
            _lastTrackKey = snap.TrackKey;
            _ = FetchLyricsForTrackAsync(snap);
        }
        else if (!snap.HasTrack && !string.IsNullOrEmpty(_lastTrackKey))
        {
            _lastTrackKey = "";
            var emptyLyr = new LyricsPayload { Source = "none" };
            _server.UpdateCurrentLyrics(emptyLyr);
            PostToWeb(new { type = "lyrics", lyrics = emptyLyr });
        }
    }

    private async Task RunShazamAsync()
    {
        PostToWeb(new { type = "shazamStatus", status = "listening" });
        var res = await _shazam.RecognizeAsync(lang: Lang);
        BeginInvoke(() => PostToWeb(new { type = "shazamResult", result = res }));
    }

    private async Task HandleLyricsActionAsync(JsonElement root)
    {
        string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
        string trackKey = _media.Latest.TrackKey;

        switch (action)
        {
            case "search":
                {
                    string q = root.TryGetProperty("query", out var qEl) ? qEl.GetString() ?? "" : "";
                    var list = await _lyrics.SearchManualAsync(q, CancellationToken.None);
                    BeginInvoke(() => PostToWeb(new { type = "lyricsSearchResults", items = list }));
                }
                break;

            case "applyCandidate":
                if (root.TryGetProperty("candidate", out var cEl))
                {
                    var cand = JsonSerializer.Deserialize<LrclibSearchCandidate>(cEl.GetRawText(), JsonOpts);
                    if (cand != null)
                    {
                        var payload = _lyrics.ApplyLrclibCandidate(trackKey, cand);
                        _server.UpdateCurrentLyrics(payload);
                        BeginInvoke(() =>
                        {
                            PostToWeb(new { type = "lyrics", lyrics = payload });
                            PostToWeb(new { type = "uiCommand", action = "toast", text = T($"Загружен текст: {cand.TrackName}", $"Loaded lyrics: {cand.TrackName}") });
                        });
                    }
                }
                break;

            case "loadUrl":
                {
                    string url = root.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                    try
                    {
                        var payload = await _lyrics.LoadFromUrlAsync(trackKey, url, CancellationToken.None, Lang);
                        _server.UpdateCurrentLyrics(payload);
                        BeginInvoke(() =>
                        {
                            PostToWeb(new { type = "lyrics", lyrics = payload });
                            PostToWeb(new { type = "uiCommand", action = "toast", text = T($"Загружено строк: {payload.Lines.Count}", $"Loaded {payload.Lines.Count} lines") });
                        });
                    }
                    catch (Exception ex)
                    {
                        BeginInvoke(() => PostToWeb(new { type = "uiCommand", action = "toast", text = T($"Ошибка загрузки: {ex.Message}", $"Load error: {ex.Message}") }));
                    }
                }
                break;

            case "loadText":
                {
                    string txt = root.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                    var payload = _lyrics.ApplyCustomText(trackKey, txt, "custom");
                    _server.UpdateCurrentLyrics(payload);
                    BeginInvoke(() =>
                    {
                        PostToWeb(new { type = "lyrics", lyrics = payload });
                        PostToWeb(new { type = "uiCommand", action = "toast", text = T($"Применено строк: {payload.Lines.Count}", $"Applied {payload.Lines.Count} lines") });
                    });
                }
                break;

            case "loadFile":
                BeginInvoke(() =>
                {
                    using var ofd = new OpenFileDialog
                    {
                        Title = T("Выберите файл субтитров (.lrc, .srt, .vtt, .txt)", "Select subtitles file (.lrc, .srt, .vtt, .txt)"),
                        Filter = T("Субтитры (*.lrc;*.srt;*.vtt;*.txt)|*.lrc;*.srt;*.vtt;*.txt|Все файлы (*.*)|*.*", "Subtitles (*.lrc;*.srt;*.vtt;*.txt)|*.lrc;*.srt;*.vtt;*.txt|All files (*.*)|*.*")
                    };
                    if (ofd.ShowDialog() == DialogResult.OK)
                    {
                        string content = ReadTextSmartEncoding(ofd.FileName);
                        var payload = _lyrics.ApplyCustomText(trackKey, content, "custom");
                        _server.UpdateCurrentLyrics(payload);
                        PostToWeb(new { type = "lyrics", lyrics = payload });
                        PostToWeb(new { type = "uiCommand", action = "toast", text = T($"Файл загружен ({payload.Lines.Count} строк)", $"File loaded ({payload.Lines.Count} lines)") });
                    }
                });
                break;
        }
    }

    private async Task FetchLyricsForTrackAsync(MediaStateSnapshot snap)
    {
        _lyricsCts?.Cancel();
        _lyricsCts = new CancellationTokenSource();
        var ct = _lyricsCts.Token;

        try
        {
            var lyrics = await _lyrics.GetLyricsAsync(snap.TrackKey, snap.Title, snap.Artist, snap.Album, snap.DurationSec, ct);
            if (!ct.IsCancellationRequested && snap.TrackKey == _lastTrackKey)
            {
                _server.UpdateCurrentLyrics(lyrics);
                BeginInvoke(() => PostToWeb(new { type = "lyrics", lyrics }));
            }
        }
        catch { }
    }

    private void SyncOverlayWebViewProcesses()
    {
        try
        {
            if (IsDisposed || _overlayEnv == null) return;
            var pids = new HashSet<int>();
            foreach (var info in _overlayEnv.GetProcessInfos())
                pids.Add(info.ProcessId);
            if (_webView.CoreWebView2 != null)
                pids.Add((int)_webView.CoreWebView2.BrowserProcessId);
            _audio.UpdateOwnedWebViewProcesses("overlay", pids);
        }
        catch { }
    }

    private void ApplyVolumeResult((int Percent, bool Muted, string TargetLabel) vol, bool showOsd)
    {
        _lastVolPercent = vol.Percent;
        _lastVolMuted = vol.Muted;
        _lastVolTarget = vol.TargetLabel;
        PostToWeb(new { type = "volume", percent = vol.Percent, muted = vol.Muted, target = vol.TargetLabel, osd = showOsd });
        if (_embeddedPlayer != null && !_embeddedPlayer.IsDisposed && _embeddedPlayer.Visible)
            _embeddedPlayer.SyncVolume(vol.Percent, vol.Muted);
    }

    private (int Percent, bool Muted, string TargetLabel) GetScopedVolumeState()
    {
        var cur = _settings.GetSnapshot();
        var src = _media.Latest;
        var vol = _audio.GetScopedVolume(cur.VolumeScope, src.SourceId, src.Platform, cur.IgnoredSources, cur.Language);
        if (_lastVolPercent < 0)
            _lastVolTarget = vol.TargetLabel;
        return vol;
    }

    private void SendInitPayload()
    {
        var snapSettings = _settings.GetSnapshot();
        var screens = Screen.AllScreens.Select((s, i) => new
        {
            index = i,
            name = AppStrings.T(snapSettings.Language,
                $"Монитор {i + 1} ({s.Bounds.Width}×{s.Bounds.Height}){(s.Primary ? " ★" : "")}",
                $"Display {i + 1} ({s.Bounds.Width}×{s.Bounds.Height}){(s.Primary ? " ★" : "")}")
        }).ToList();

        var vol = GetScopedVolumeState();
        PostToWeb(new
        {
            type = "init",
            settings = snapSettings,
            monitors = screens,
            bridgePortBusy = !_server.IsRunning,
            extensionPath = Path.Combine(AppContext.BaseDirectory, "browser-extension"),
            workspaceExtensionPath = Path.Combine(Directory.GetCurrentDirectory(), "browser-extension"),
            volume = new { percent = vol.Percent, muted = vol.Muted, target = vol.TargetLabel },
            hotkeyConflicts = _failedHotkeys.ToArray()
        });
    }

    private static string ReadTextSmartEncoding(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            return System.Text.Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
        try
        {
            var strictUtf8 = new System.Text.UTF8Encoding(false, true);
            return strictUtf8.GetString(raw);
        }
        catch
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            return System.Text.Encoding.GetEncoding(1251).GetString(raw);
        }
    }

    private void PostToWeb(object payload)
    {
        if (!_webReady || IsDisposed || _webView.CoreWebView2 == null) return;
        try
        {
            string json = JsonSerializer.Serialize(payload, JsonOpts);
            _webView.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch { }
    }

    private string FormatTrayLabel(string title, string actionKey)
    {
        if (_settings.Current.Hotkeys.TryGetValue(actionKey, out string? hk) && !string.IsNullOrWhiteSpace(hk))
            return $"{title} ({hk})";
        return title;
    }

    private void SetupTray()
    {
        var menu = new ContextMenuStrip();
        _miVisible = new ToolStripMenuItem(FormatTrayLabel(T("Показать оверлей", "Show Overlay"), "toggleVisible"), null, (_, _) => ToggleVisibility()) { Checked = _settings.Current.Visible };
        _miSettings = new ToolStripMenuItem(T("Настройки (открыть в оверлее)", "Settings (open in overlay)"), null, (_, _) => OpenModalFromTray("settings"));
        _miDrawer = new ToolStripMenuItem(T("Плейлисты, Эквалайзер и Джем", "Playlists, Equalizer & Jam"), null, (_, _) => OpenModalFromTray("drawer"));
        _miShazam = new ToolStripMenuItem(FormatTrayLabel(T("Шазам — распознать трек", "Shazam — recognize track"), "shazam"), null, (_, _) =>
        {
            ToggleVisibility(true);
            _ = RunShazamAsync();
        });
        _miEmbedded = new ToolStripMenuItem(T("Встроенный плеер (YouTube Music / Яндекс)", "Built-in Player (YouTube Music / Yandex)"), null, (_, _) => OpenEmbeddedPlayer());
        _miPin = new ToolStripMenuItem(FormatTrayLabel(T("Закрепить раскрытым", "Pin expanded"), "togglePin"), null, (_, _) =>
        {
            _settings.Patch(s => s.PinExpanded = !s.PinExpanded);
        }) { Checked = _settings.Current.PinExpanded };
        _miGameMode = new ToolStripMenuItem(FormatTrayLabel(T("Игровой режим / сквозные клики", "Game Mode (click-through)"), "toggleGameMode"), null, (_, _) =>
        {
            _settings.Patch(s => s.ClickThroughGameMode = !s.ClickThroughGameMode);
        }) { Checked = _settings.Current.ClickThroughGameMode };
        _miLyrics = new ToolStripMenuItem(FormatTrayLabel(T("Субтитры / Текст песен", "Lyrics / Subtitles"), "toggleLyrics"), null, (_, _) =>
        {
            _settings.Patch(s => s.LyricsEnabled = !s.LyricsEnabled);
        }) { Checked = _settings.Current.LyricsEnabled };
        _miExit = new ToolStripMenuItem(T("Выход", "Exit"), null, (_, _) => ExitApplication());

        menu.Items.AddRange(new ToolStripItem[]
        {
            _miVisible,
            new ToolStripSeparator(),
            _miSettings,
            _miDrawer,
            _miShazam,
            _miEmbedded,
            new ToolStripSeparator(),
            _miPin,
            _miGameMode,
            _miLyrics,
            new ToolStripSeparator(),
            _miExit
        });

        _trayIcon = new NotifyIcon
        {
            Icon = CreateTrayIcon(),
            Text = T("PulseOverlay — Музыкальный оверлей", "PulseOverlay — Music Overlay"),
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ToggleVisibility();
    }

    private void SyncTrayChecks()
    {
        if (_miVisible != null)
        {
            _miVisible.Checked = _settings.Current.Visible;
            _miVisible.Text = FormatTrayLabel(T("Показать оверлей", "Show Overlay"), "toggleVisible");
        }
        if (_miSettings != null)
            _miSettings.Text = T("Настройки (открыть в оверлее)", "Settings (open in overlay)");
        if (_miDrawer != null)
            _miDrawer.Text = T("Плейлисты, Эквалайзер и Джем", "Playlists, Equalizer & Jam");
        if (_miEmbedded != null)
            _miEmbedded.Text = T("Встроенный плеер (YouTube Music / Яндекс)", "Built-in Player (YouTube Music / Yandex)");
        if (_miGameMode != null)
        {
            _miGameMode.Checked = _settings.Current.ClickThroughGameMode;
            _miGameMode.Text = FormatTrayLabel(T("Игровой режим / сквозные клики", "Game Mode (click-through)"), "toggleGameMode");
        }
        if (_miLyrics != null)
        {
            _miLyrics.Checked = _settings.Current.LyricsEnabled;
            _miLyrics.Text = FormatTrayLabel(T("Субтитры / Текст песен", "Lyrics / Subtitles"), "toggleLyrics");
        }
        if (_miPin != null)
        {
            _miPin.Checked = _settings.Current.PinExpanded;
            _miPin.Text = FormatTrayLabel(T("Закрепить раскрытым", "Pin expanded"), "togglePin");
        }
        if (_miShazam != null)
        {
            _miShazam.Text = FormatTrayLabel(T("Шазам — распознать трек", "Shazam — recognize track"), "shazam");
        }
        if (_miExit != null)
            _miExit.Text = T("Выход", "Exit");
        if (_trayIcon != null)
            _trayIcon.Text = T("PulseOverlay — Музыкальный оверлей", "PulseOverlay — Music Overlay");
    }

    private void OpenModalFromTray(string target)
    {
        ToggleVisibility(true);
        PostToWeb(new { type = "uiCommand", action = target });
    }

    private void ToggleVisibility(bool? forceVisible = null)
    {
        bool next = forceVisible ?? !_settings.Current.Visible;
        _settings.Patch(s => s.Visible = next);
        Visible = next;
        if (next) TopMost = _settings.Current.TopMost;
    }

    private void RegisterGlobalHotkeys()
    {
        if (!IsHandleCreated) return;
        UnregisterGlobalHotkeys();
        _failedHotkeys.Clear();

        var hotkeys = _settings.GetSnapshot().Hotkeys;
        foreach (var kv in hotkeys)
        {
            if (string.IsNullOrWhiteSpace(kv.Value)) continue;
            if (NativeInterop.TryParseHotkey(kv.Value, out uint mods, out uint vk))
            {
                int id = _nextHotkeyId++;
                if (NativeInterop.RegisterHotKey(Handle, id, mods, vk))
                    _hotkeyActions[id] = kv.Key;
                else
                    _failedHotkeys.Add(kv.Key);
            }
            else
            {
                _failedHotkeys.Add(kv.Key);
            }
        }
    }

    private void UnregisterGlobalHotkeys()
    {
        if (!IsHandleCreated) return;
        foreach (int id in _hotkeyActions.Keys.ToArray())
            NativeInterop.UnregisterHotKey(Handle, id);
        _hotkeyActions.Clear();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeInterop.WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (_hotkeyActions.TryGetValue(id, out string? action))
            {
                switch (action)
                {
                    case "toggleVisible":
                        ToggleVisibility();
                        break;
                    case "toggleGameMode":
                        _settings.Patch(s => s.ClickThroughGameMode = !s.ClickThroughGameMode);
                        PostToWeb(new
                        {
                            type = "uiCommand",
                            action = "toast",
                            text = _settings.Current.ClickThroughGameMode
                                ? T("Игровой режим: сквозные клики ВКЛ (удерживайте Alt)", "Game Mode: click-through ON (hold Alt)")
                                : T("Игровой режим: сквозные клики ВЫКЛ", "Game Mode: click-through OFF")
                        });
                        break;
                    case "toggleLyrics":
                        _settings.Patch(s => s.LyricsEnabled = !s.LyricsEnabled);
                        break;
                    case "togglePin":
                        _settings.Patch(s => s.PinExpanded = !s.PinExpanded);
                        break;
                    case "playPause":
                        _ = _media.PlayPauseAsync();
                        break;
                    case "nextTrack":
                        _ = _media.NextAsync();
                        break;
                    case "prevTrack":
                        _ = _media.PreviousAsync();
                        break;
                    case "shazam":
                        ToggleVisibility(true);
                        _ = RunShazamAsync();
                        break;
                    case "volUp":
                        {
                            var cur = _settings.Current;
                            var src = _media.Latest;
                            var vol = _audio.AdjustScopedVolume(5, cur.VolumeScope, src.SourceId, src.Platform, cur.IgnoredSources, cur.Language);
                            ApplyVolumeResult(vol, showOsd: true);
                        }
                        break;
                    case "volDown":
                        {
                            var cur = _settings.Current;
                            var src = _media.Latest;
                            var vol = _audio.AdjustScopedVolume(-5, cur.VolumeScope, src.SourceId, src.Platform, cur.IgnoredSources, cur.Language);
                            ApplyVolumeResult(vol, showOsd: true);
                        }
                        break;
                }
            }
        }
        base.WndProc(ref m);
    }

    private static Icon CreateTrayIcon()
    {
        var embedded = NativeInterop.LoadAppIcon(SystemInformation.SmallIconSize);
        if (embedded != null) return embedded;

        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = new GraphicsPath();
            path.AddEllipse(2, 2, 28, 28);
            using var grad = new LinearGradientBrush(new Point(0, 0), new Point(32, 32),
                Color.FromArgb(124, 92, 255), Color.FromArgb(0, 212, 255));
            g.FillPath(grad, path);

            using var pen = new Pen(Color.White, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(pen, 10, 19, 10, 13);
            g.DrawLine(pen, 14, 22, 14, 10);
            g.DrawLine(pen, 18, 20, 18, 12);
            g.DrawLine(pen, 22, 18, 22, 14);
        }
        IntPtr hIcon = bmp.GetHicon();
        using var temp = Icon.FromHandle(hIcon);
        var cloned = (Icon)temp.Clone();
        NativeInterop.DestroyIcon(hIcon);
        return cloned;
    }
}
