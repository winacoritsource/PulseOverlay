using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PulseOverlay.Services;

/// <summary>
/// Frameless dark-glass WebView2 Music Hub window so the user can open YouTube Music playlists,
/// YouTube Mixes ("Джем"), Yandex Music, SoundCloud or Spotify inside a sleek native-feeling UI.
/// </summary>
public sealed class EmbeddedPlayerForm : Form
{
    private const int RESIZE_BORDER = 5;

    private readonly MediaBridgeService _media;
    private readonly LyricsService _lyrics;
    private readonly AudioMeterService _audio;
    private readonly SettingsService _settings;
    private readonly Func<Rectangle>? _getOverlayCardScreenBounds;
    private readonly Func<bool>? _isPointerOrFocusOnOverlay;

    private readonly WebView2 _barWebView;
    private readonly WebView2 _webView;
    private CoreWebView2Environment? _hubEnv;
    private readonly System.Windows.Forms.Timer _blurTimer;
    private bool _barReady;
    private bool _playerReady;
    private bool _allowClose;
    private bool _isMiniMode;
    private bool _autoMinimized;
    private bool _wasMaximizedBeforeMini;
    private Rectangle _expandedBounds = Rectangle.Empty;
    private DateTime _lastExpandedAt = DateTime.MinValue;
    private DateTime _lastUrlSavedUtc = DateTime.MinValue;
    private string _pendingUrl = "https://music.youtube.com";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public EmbeddedPlayerForm(
        MediaBridgeService media,
        LyricsService lyrics,
        AudioMeterService audio,
        SettingsService settings,
        Func<Rectangle>? getOverlayCardScreenBounds = null,
        Func<bool>? isPointerOrFocusOnOverlay = null)
    {
        _media = media;
        _lyrics = lyrics;
        _audio = audio;
        _settings = settings;
        _getOverlayCardScreenBounds = getOverlayCardScreenBounds;
        _isPointerOrFocusOnOverlay = isPointerOrFocusOnOverlay;

        if (!string.IsNullOrWhiteSpace(_settings.Current.HubLastUrl))
            _pendingUrl = _settings.Current.HubLastUrl;

        Text = AppStrings.T(_settings.Current.Language, "PulseHub — Музыкальный хаб", "PulseHub — Music Hub");
        var hubIcon = NativeInterop.LoadAppIcon();
        if (hubIcon != null) Icon = hubIcon;
        Width = 1140;
        Height = 740;
        MinimumSize = new Size(780, 500);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.None;
        Padding = new Padding(RESIZE_BORDER);
        BackColor = Color.FromArgb(14, 16, 24);
        ForeColor = Color.White;
        TopMost = _settings.Current.HubTopMost;

        _barWebView = new WebView2
        {
            Dock = DockStyle.Top,
            Height = 84,
            BackColor = Color.FromArgb(14, 16, 24)
        };

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(14, 16, 24)
        };

        Controls.Add(_webView);
        Controls.Add(_barWebView);

        _media.StateUpdated += OnMediaStateUpdated;

        _blurTimer = new System.Windows.Forms.Timer { Interval = 180 };
        _blurTimer.Tick += (_, _) =>
        {
            _blurTimer.Stop();
            try
            {
                if (IsDisposed || !Visible || WindowState == FormWindowState.Minimized) return;
                if ((DateTime.UtcNow - _lastExpandedAt).TotalMilliseconds < 340) return;

                IntPtr fg = NativeInterop.GetForegroundWindow();
                if (fg == Handle || NativeInterop.IsChild(Handle, fg) || NativeInterop.GetWindow(fg, NativeInterop.GW_OWNER) == Handle)
                    return;
                if (_barWebView.ContainsFocus || _webView.ContainsFocus || ContainsFocus)
                    return;

                bool onOverlay = _isPointerOrFocusOnOverlay?.Invoke() == true;

                if (!onOverlay && _settings.Current.HubHideOnOutsideClick)
                {
                    SaveLastUrl(forceDisk: true);
                    Hide();
                    return;
                }

                if (_settings.Current.HubMinimizeOnOutsideClick && !_isMiniMode && !onOverlay)
                {
                    SetMiniMode(true, autoTriggered: true);
                }
            }
            catch { }
        };

        Deactivate += (_, _) =>
        {
            if ((_settings.Current.HubMinimizeOnOutsideClick || _settings.Current.HubHideOnOutsideClick) &&
                Visible && WindowState != FormWindowState.Minimized)
            {
                _blurTimer.Stop();
                _blurTimer.Start();
            }
        };
        Activated += (_, _) =>
        {
            _blurTimer.Stop();
            TopMost = _settings.Current.HubTopMost;
        };

        FormClosing += (_, e) =>
        {
            if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                _blurTimer.Stop();
                SaveLastUrl(forceDisk: true);
                Hide();
            }
        };

        _ = InitAsync();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeInterop.EnableRoundedDarkWindow(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeInterop.WM_NCHITTEST && WindowState == FormWindowState.Normal)
        {
            base.WndProc(ref m);
            long lp = m.LParam.ToInt64();
            int sx = unchecked((short)(lp & 0xFFFF));
            int sy = unchecked((short)((lp >> 16) & 0xFFFF));
            Point pt = PointToClient(new Point(sx, sy));
            bool left = pt.X <= RESIZE_BORDER + 2;
            bool right = pt.X >= ClientSize.Width - RESIZE_BORDER - 2;
            bool top = pt.Y <= RESIZE_BORDER + 2;
            bool bottom = pt.Y >= ClientSize.Height - RESIZE_BORDER - 2;

            if (top && left) { m.Result = (IntPtr)NativeInterop.HTTOPLEFT; return; }
            if (top && right) { m.Result = (IntPtr)NativeInterop.HTTOPRIGHT; return; }
            if (bottom && left) { m.Result = (IntPtr)NativeInterop.HTBOTTOMLEFT; return; }
            if (bottom && right) { m.Result = (IntPtr)NativeInterop.HTBOTTOMRIGHT; return; }
            if (left) { m.Result = (IntPtr)NativeInterop.HTLEFT; return; }
            if (right) { m.Result = (IntPtr)NativeInterop.HTRIGHT; return; }
            if (top) { m.Result = (IntPtr)NativeInterop.HTTOP; return; }
            if (bottom) { m.Result = (IntPtr)NativeInterop.HTBOTTOM; return; }
            return;
        }
        base.WndProc(ref m);
    }

    private async Task InitAsync()
    {
        string userData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PulseOverlay",
            "PlayerProfile");
        Directory.CreateDirectory(userData);

        var env = await CoreWebView2Environment.CreateAsync(null, userData);
        _hubEnv = env;
        env.ProcessInfosChanged += (_, _) => SyncHubWebViewProcesses();

        // 1. Custom Glass Header WebView
        await _barWebView.EnsureCoreWebView2Async(env);
        SyncHubWebViewProcesses();
        _barWebView.DefaultBackgroundColor = Color.FromArgb(14, 16, 24);
        var bs = _barWebView.CoreWebView2.Settings;
        bs.AreDefaultContextMenusEnabled = false;
        bs.IsStatusBarEnabled = false;
        bs.IsZoomControlEnabled = false;

        string uiDir = Path.Combine(AppContext.BaseDirectory, "ui");
        if (!Directory.Exists(uiDir))
            uiDir = Path.Combine(Directory.GetCurrentDirectory(), "ui");

        _barWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "pulse.local",
            uiDir,
            CoreWebView2HostResourceAccessKind.Allow);
        _barWebView.CoreWebView2.WebMessageReceived += OnBarMessage;
        _barWebView.CoreWebView2.Navigate("https://pulse.local/hub_bar.html");

        // 2. Main Music Platform WebView
        await _webView.EnsureCoreWebView2Async(env);
        _webView.DefaultBackgroundColor = Color.FromArgb(14, 16, 24);
        _playerReady = true;
        _audio.MarkEmbeddedHubOpen(true);
        SyncHubWebViewProcesses();

        _webView.CoreWebView2.SourceChanged += (_, _) =>
        {
            string src = _webView.CoreWebView2.Source ?? "";
            RecordVisitedUrl(src);
            PostToBar(new { type = "urlChanged", url = src });
        };
        _webView.CoreWebView2.NavigationStarting += (_, args) =>
        {
            PostToBar(new { type = "urlChanged", url = args.Uri });
        };
        _webView.CoreWebView2.WebMessageReceived += OnBridgeMessage;
        _webView.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        _webView.CoreWebView2.WebResourceRequested += (_, args) =>
        {
            if (_settings.Current.HubAdBlock && ShouldBlockAdUrl(args.Request.Uri))
            {
                try
                {
                    var (status, reason, ctype, body) = BuildStealthAdResponse(args.Request.Uri);
                    var ms = body.Length > 0 ? new MemoryStream(body, writable: false) : null;
                    string corsHdr = "";
                    try
                    {
                        if (args.Request.Headers.Contains("Origin"))
                        {
                            string orig = args.Request.Headers.GetHeader("Origin");
                            corsHdr = $"Access-Control-Allow-Origin: {orig}\r\nAccess-Control-Allow-Credentials: true\r\n";
                        }
                    }
                    catch { }
                    args.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(
                        ms, status, reason, $"Content-Type: {ctype}\r\n{corsHdr}");
                }
                catch { }
            }
        };

        await _webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(BuildInjectedBridgeScript(_settings.Current.HubAdBlock));
        _webView.CoreWebView2.NavigationCompleted += (_, _) =>
        {
            ApplyEq(_settings.Current);
            ApplyAdBlockState(_settings.Current.HubAdBlock);
        };
        _webView.CoreWebView2.Navigate(_pendingUrl);
    }

    public void ForceCloseForExit()
    {
        _allowClose = true;
        try { _blurTimer.Stop(); } catch { }
        try { SaveLastUrl(forceDisk: true); } catch { }
        try { Hide(); } catch { }
        try { Close(); } catch { }
    }

    public void EnsureExpanded()
    {
        if (IsDisposed) return;
        if (_isMiniMode) SetMiniMode(false, autoTriggered: false);
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
    }

    public void ApplySettings(OverlaySettings s)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => ApplySettings(s));
            return;
        }
        TopMost = s.HubTopMost;
        Text = AppStrings.T(s.Language, "PulseHub — Музыкальный хаб", "PulseHub — Music Hub");
        PostToBar(new { type = "language", value = s.Language });
        PostToBar(new { type = "topMost", value = TopMost });
        ApplyAdBlockState(s.HubAdBlock);
        PostToBar(new { type = "adBlock", value = s.HubAdBlock });
        if (!s.HubMinimizeOnOutsideClick && _isMiniMode && _autoMinimized)
            SetMiniMode(false, autoTriggered: false);
        else if (_isMiniMode)
            RepositionMiniWindow();
    }

    public static string DetectPlatformKey(string? url)
    {
        string u = (url ?? "").ToLowerInvariant();
        if (u.Contains("music.youtube")) return "ytmusic";
        if (u.Contains("youtube.com") || u.Contains("youtu.be")) return "youtube";
        if (u.Contains("music.yandex")) return "yandex";
        if (u.Contains("soundcloud.com")) return "soundcloud";
        if (u.Contains("spotify.com")) return "spotify";
        return "";
    }

    public void OpenPlatform(string platform, string homeUrl, bool forceHome)
    {
        EnsureExpanded();
        string curUrl = _playerReady ? (_webView.CoreWebView2?.Source ?? _pendingUrl) : _pendingUrl;
        string p = string.IsNullOrWhiteSpace(platform) ? DetectPlatformKey(homeUrl) : platform;

        if (forceHome)
        {
            NavigateTo(homeUrl);
            return;
        }

        if (!string.IsNullOrEmpty(p) && DetectPlatformKey(curUrl) == p && !string.IsNullOrWhiteSpace(curUrl))
        {
            PostToBar(new { type = "urlChanged", url = curUrl });
            return;
        }

        var snapCur = _settings.GetSnapshot();
        if (!string.IsNullOrEmpty(p) &&
            snapCur.HubLastUrls.TryGetValue(p, out string? savedUrl) &&
            !string.IsNullOrWhiteSpace(savedUrl))
        {
            NavigateTo(savedUrl);
            return;
        }

        NavigateTo(homeUrl);
    }

    private void RecordVisitedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return;

        string low = url.ToLowerInvariant();
        if (low.Contains("accounts.google.") || low.Contains("accounts.spotify.") || low.Contains("oauth.yandex.") || low.Contains("id.vk."))
            return;

        string plat = DetectPlatformKey(url);
        bool shouldWriteDisk = (DateTime.UtcNow - _lastUrlSavedUtc).TotalSeconds >= 2.5;
        if (shouldWriteDisk) _lastUrlSavedUtc = DateTime.UtcNow;
        _settings.RecordHubUrl(plat, url, forceSave: shouldWriteDisk);
    }

    private void SaveLastUrl(bool forceDisk)
    {
        if (!forceDisk && (DateTime.UtcNow - _lastUrlSavedUtc).TotalSeconds < 2.5)
            return;
        _lastUrlSavedUtc = DateTime.UtcNow;
        _settings.Save();
    }

    public void RepositionMiniWindow()
    {
        if (!_isMiniMode || IsDisposed) return;
        var card = _getOverlayCardScreenBounds?.Invoke() ?? Rectangle.Empty;
        var wa = Screen.FromHandle(Handle).WorkingArea;
        if (card.Width < 40 || card.Height < 20)
            card = new Rectangle(wa.Left + wa.Width / 2 - 160, wa.Top + 16, 320, 62);
        else
            wa = Screen.FromRectangle(card).WorkingArea;

        int miniW = Math.Clamp(520, 380, Math.Max(380, wa.Width - 24));
        int miniH = 96;
        string dock = (_settings.Current.HubMiniDockPosition ?? "below").ToLowerInvariant();
        int miniX, miniY;

        if (dock == "left")
        {
            miniX = card.Left - miniW - 10;
            if (miniX < wa.Left + 6 && card.Right + miniW + 10 <= wa.Right - 6)
                miniX = card.Right + 10;
            miniY = card.Top;
        }
        else if (dock == "right")
        {
            miniX = card.Right + 10;
            if (miniX + miniW > wa.Right - 6 && card.Left - miniW - 10 >= wa.Left + 6)
                miniX = card.Left - miniW - 10;
            miniY = card.Top;
        }
        else
        {
            miniX = card.Left + (card.Width - miniW) / 2;
            miniY = card.Bottom + 10;
            if (miniY + miniH > wa.Bottom - 6)
                miniY = card.Top - miniH - 10;
        }

        miniX = Math.Clamp(miniX, wa.Left + 6, Math.Max(wa.Left + 6, wa.Right - miniW - 6));
        miniY = Math.Clamp(miniY, wa.Top + 6, Math.Max(wa.Top + 6, wa.Bottom - miniH - 6));
        Bounds = new Rectangle(miniX, miniY, miniW, miniH);
        TopMost = _settings.Current.HubTopMost;
    }

    public void ApplyAdBlockState(bool enabled)
    {
        if (!_playerReady || IsDisposed || _webView.CoreWebView2 == null) return;
        string flag = enabled ? "true" : "false";
        BeginInvoke(() =>
        {
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.__pulseSetAdBlock && window.__pulseSetAdBlock({flag});");
        });
    }

    private void SetMiniMode(bool mini, bool autoTriggered)
    {
        if (IsDisposed) return;
        if (mini)
        {
            if (_isMiniMode)
            {
                if (!autoTriggered) _autoMinimized = false;
                return;
            }
            _wasMaximizedBeforeMini = WindowState == FormWindowState.Maximized;
            if (_wasMaximizedBeforeMini)
            {
                _expandedBounds = RestoreBounds.Width >= 600 ? RestoreBounds : new Rectangle(Left, Top, 1140, 740);
                WindowState = FormWindowState.Normal;
                Padding = new Padding(RESIZE_BORDER);
            }
            else
            {
                _expandedBounds = Bounds;
            }

            _isMiniMode = true;
            _autoMinimized = autoTriggered;
            MinimumSize = new Size(360, 90);
            RepositionMiniWindow();
            PostToBar(new { type = "miniMode", value = true });
        }
        else
        {
            _isMiniMode = false;
            _autoMinimized = false;
            _lastExpandedAt = DateTime.UtcNow;
            MinimumSize = new Size(780, 500);
            var wa = Screen.FromHandle(Handle).WorkingArea;
            if (_expandedBounds.Width >= 780 && _expandedBounds.Height >= 500)
            {
                int w = Math.Min(_expandedBounds.Width, wa.Width);
                int h = Math.Min(_expandedBounds.Height, wa.Height);
                int x = Math.Clamp(_expandedBounds.Left, wa.Left, Math.Max(wa.Left, wa.Right - w));
                int y = Math.Clamp(_expandedBounds.Top, wa.Top, Math.Max(wa.Top, wa.Bottom - h));
                Bounds = new Rectangle(x, y, w, h);
            }
            else
            {
                int x = Math.Clamp(Left - 300, wa.Left, Math.Max(wa.Left, wa.Right - 1140));
                int y = Math.Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - 740));
                Bounds = new Rectangle(x, y, 1140, 740);
            }
            if (_wasMaximizedBeforeMini)
            {
                _wasMaximizedBeforeMini = false;
                MaximizedBounds = wa;
                Padding = new Padding(0);
                WindowState = FormWindowState.Maximized;
            }
            PostToBar(new { type = "miniMode", value = false });
        }
    }

    public static bool ShouldBlockAdUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        string host = uri.Host.ToLowerInvariant();
        string pathAndQuery = uri.PathAndQuery.ToLowerInvariant();

        if (host is "pulse.local" or "localhost" or "127.0.0.1")
            return false;
        if (host is "accounts.google.com" or "accounts.spotify.com" or "oauth.yandex.ru" or "id.vk.com")
            return false;

        if (HasDomainMatch(host, "doubleclick.net") ||
            HasDomainMatch(host, "googlesyndication.com") ||
            HasDomainMatch(host, "googleadservices.com") ||
            HasDomainMatch(host, "moatads.com") ||
            HasDomainMatch(host, "adsafeprotected.com") ||
            HasDomainMatch(host, "scorecardresearch.com") ||
            HasDomainMatch(host, "adnxs.com") ||
            HasDomainMatch(host, "criteo.com") ||
            HasDomainMatch(host, "criteo.net") ||
            HasDomainMatch(host, "taboola.com") ||
            HasDomainMatch(host, "outbrain.com") ||
            HasDomainMatch(host, "pubmatic.com") ||
            HasDomainMatch(host, "rubiconproject.com") ||
            HasDomainMatch(host, "openx.net") ||
            HasDomainMatch(host, "casalemedia.com") ||
            HasDomainMatch(host, "yandexadexchange.net") ||
            HasDomainMatch(host, "awaps.yandex.net") ||
            HasDomainMatch(host, "promoted.soundcloud.com") ||
            HasDomainMatch(host, "adeventtracker.spotify.com") ||
            HasDomainMatch(host, "pixel.spotify.com") ||
            host is "an.yandex.ru" or "bs.yandex.ru" or "ads.vk.com" or "ad.mail.ru" ||
            host.StartsWith("adservice.google.", StringComparison.Ordinal))
        {
            return true;
        }

        if (HasDomainMatch(host, "music.yandex.ru") && pathAndQuery.Contains("/handlers/ad"))
            return true;

        if (HasDomainMatch(host, "youtube.com") || HasDomainMatch(host, "youtube-nocookie.com"))
        {
            if (pathAndQuery.Contains("/pagead/") ||
                pathAndQuery.Contains("/api/stats/ads") ||
                pathAndQuery.Contains("/get_midroll_info") ||
                pathAndQuery.Contains("/youtubei/v1/player/ad_break") ||
                pathAndQuery.Contains("adformat=") ||
                pathAndQuery.Contains("adunit="))
            {
                return true;
            }
        }

        if (HasDomainMatch(host, "googlevideo.com"))
        {
            if (pathAndQuery.Contains("&adformat=") ||
                pathAndQuery.Contains("?adformat=") ||
                pathAndQuery.Contains("&oad=") ||
                pathAndQuery.Contains("&ctier=l"))
            {
                return true;
            }
        }

        if (HasDomainMatch(host, "spotify.com"))
        {
            if (pathAndQuery.Contains("/ad-logic/") ||
                pathAndQuery.Contains("/ads/v1/") ||
                pathAndQuery.Contains("/ads/v2/"))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly byte[] TransparentGif1x1 =
        Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");

    private static readonly byte[] JsAdStatusStub =
        System.Text.Encoding.UTF8.GetBytes("window.google_ad_status=1;\n");

    private static readonly byte[] JsAdsStub =
        System.Text.Encoding.UTF8.GetBytes("window.google_ad_status=1;window.adsbygoogle=window.adsbygoogle||[];if(!window.adsbygoogle.push)window.adsbygoogle.push=function(){};\n");

    private static readonly byte[] JsonEmptyStub =
        System.Text.Encoding.UTF8.GetBytes("{}");

    /// <summary>
    /// Returns benign 200 OK stubs for bait/script/JSON ad checks instead of 403 Forbidden,
    /// preventing YouTube's anti-adblock detector from triggering enforcement dialogs.
    /// </summary>
    public static (int StatusCode, string Reason, string ContentType, byte[] Body) BuildStealthAdResponse(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return (204, "No Content", "text/plain", Array.Empty<byte>());

        string host = uri.Host.ToLowerInvariant();
        string pathAndQuery = uri.PathAndQuery.ToLowerInvariant();
        string absPath = uri.AbsolutePath.ToLowerInvariant();

        if (HasDomainMatch(host, "googlevideo.com") || HasDomainMatch(host, "spotify.com"))
            return (204, "No Content", "text/plain", Array.Empty<byte>());

        if (absPath.EndsWith("ad_status.js", StringComparison.Ordinal))
            return (200, "OK", "application/javascript; charset=utf-8", JsAdStatusStub);

        if (absPath.EndsWith(".js", StringComparison.Ordinal) ||
            pathAndQuery.Contains("adsbygoogle") ||
            pathAndQuery.Contains("/pagead/js") ||
            pathAndQuery.Contains("/gpt.js") ||
            pathAndQuery.Contains("/ima3.js"))
            return (200, "OK", "application/javascript; charset=utf-8", JsAdsStub);

        if (pathAndQuery.Contains("/youtubei/v1/player/ad_break") ||
            pathAndQuery.Contains("/get_midroll_info") ||
            pathAndQuery.Contains("/pagead/id") ||
            pathAndQuery.Contains("/handlers/ad") ||
            absPath.EndsWith(".json", StringComparison.Ordinal))
            return (200, "OK", "application/json; charset=utf-8", JsonEmptyStub);

        return (200, "OK", "image/gif", TransparentGif1x1);
    }

    private static bool HasDomainMatch(string host, string domain) =>
        host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);

    public void ApplyEq(OverlaySettings s)
    {
        if (!_playerReady || IsDisposed) return;
        string eqJson = JsonSerializer.Serialize(new
        {
            enabled = s.EqEnabled,
            gains = s.EqGains,
            preampDb = s.EqPreampDb
        }, JsonOpts);
        BeginInvoke(() =>
        {
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.__pulseApplyEq && window.__pulseApplyEq({eqJson});");
        });
    }

    public void NavigateTo(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        url = url.Trim();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url;

        _pendingUrl = url;
        PostToBar(new { type = "urlChanged", url });
        if (_playerReady) _webView.CoreWebView2.Navigate(url);
    }

    public void SyncVolume(int percent, bool muted)
    {
        PostToBar(new { type = "volume", percent, muted });
    }

    public void ExecuteCommand(string action, object? value)
    {
        if (!_playerReady) return;
        string jsVal = value == null ? "null" : JsonSerializer.Serialize(value, JsonOpts);
        BeginInvoke(() =>
        {
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.__pulseCmd && window.__pulseCmd({JsonSerializer.Serialize(action)}, {jsVal});");
        });
    }

    private void OnMediaStateUpdated(MediaStateSnapshot snap)
    {
        if (!_barReady || IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => OnMediaStateUpdated(snap));
            return;
        }
        if (snap.HasTrack)
            PostToBar(new { type = "theme", c1 = snap.PrimaryColor, c2 = snap.SecondaryColor });
    }

    private void OnBarMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";

            switch (type)
            {
                case "ready":
                    _barReady = true;
                    {
                        var cur = _settings.GetSnapshot();
                        var snap = _media.Latest;
                        string srcId = snap.HasTrack ? snap.SourceId : "bridge:embedded-hub";
                        var vol = _audio.GetScopedVolume(cur.VolumeScope, srcId, snap.Platform, cur.IgnoredSources, cur.Language);
                        PostToBar(new { type = "language", value = cur.Language });
                        PostToBar(new { type = "volume", percent = vol.Percent, muted = vol.Muted });
                    }
                    PostToBar(new { type = "urlChanged", url = _playerReady ? _webView.CoreWebView2.Source : _pendingUrl });
                    PostToBar(new { type = "topMost", value = TopMost });
                    PostToBar(new { type = "adBlock", value = _settings.Current.HubAdBlock });
                    PostToBar(new { type = "miniMode", value = _isMiniMode });
                    if (_media.Latest.HasTrack)
                        PostToBar(new { type = "theme", c1 = _media.Latest.PrimaryColor, c2 = _media.Latest.SecondaryColor });
                    break;

                case "toggleMini":
                    SetMiniMode(!_isMiniMode, autoTriggered: false);
                    break;

                case "expandIfAutoMini":
                    if (_isMiniMode && _autoMinimized)
                        SetMiniMode(false, autoTriggered: false);
                    break;

                case "toggleAdBlock":
                    _settings.Patch(s => s.HubAdBlock = !s.HubAdBlock);
                    ApplyAdBlockState(_settings.Current.HubAdBlock);
                    PostToBar(new { type = "adBlock", value = _settings.Current.HubAdBlock });
                    break;

                case "startDrag":
                    if (WindowState == FormWindowState.Maximized)
                    {
                        var cursor = Cursor.Position;
                        WindowState = FormWindowState.Normal;
                        Location = new Point(cursor.X - Width / 2, Math.Max(0, cursor.Y - 24));
                    }
                    NativeInterop.ReleaseCapture();
                    NativeInterop.SendMessage(Handle, NativeInterop.WM_NCLBUTTONDOWN, (IntPtr)NativeInterop.HTCAPTION, IntPtr.Zero);
                    break;

                case "toggleMaximize":
                    if (_isMiniMode)
                    {
                        SetMiniMode(false, autoTriggered: false);
                        break;
                    }
                    if (WindowState == FormWindowState.Maximized)
                    {
                        WindowState = FormWindowState.Normal;
                        Padding = new Padding(RESIZE_BORDER);
                    }
                    else
                    {
                        MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
                        Padding = new Padding(0);
                        WindowState = FormWindowState.Maximized;
                    }
                    break;

                case "toggleTopMost":
                    TopMost = !TopMost;
                    _settings.Patch(s => s.HubTopMost = TopMost, notify: false);
                    PostToBar(new { type = "topMost", value = TopMost });
                    break;

                case "openPlatform":
                    {
                        string plat = root.TryGetProperty("platform", out var p) ? p.GetString() ?? "" : "";
                        string home = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                        bool forceHome = root.TryGetProperty("forceHome", out var fh) && fh.GetBoolean();
                        OpenPlatform(plat, home, forceHome);
                    }
                    break;

                case "navigate":
                    if (_isMiniMode && _autoMinimized) SetMiniMode(false, autoTriggered: false);
                    NavigateTo(root.TryGetProperty("url", out var navUrl) ? navUrl.GetString() ?? "" : "");
                    break;

                case "nav":
                    {
                        string act = root.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
                        if (!_playerReady) break;
                        if (act == "back" && _webView.CoreWebView2.CanGoBack) _webView.CoreWebView2.GoBack();
                        else if (act == "forward" && _webView.CoreWebView2.CanGoForward) _webView.CoreWebView2.GoForward();
                        else if (act == "reload") _webView.CoreWebView2.Reload();
                    }
                    break;

                case "window":
                    {
                        string act = root.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
                        if (act == "minimize") WindowState = FormWindowState.Minimized;
                        else if (act == "hide")
                        {
                            SaveLastUrl(forceDisk: true);
                            Hide();
                        }
                    }
                    break;

                case "setVolume":
                    if (root.TryGetProperty("percent", out var pv))
                    {
                        var cur = _settings.GetSnapshot();
                        var snap = _media.Latest;
                        string srcId = snap.HasTrack ? snap.SourceId : "bridge:embedded-hub";
                        var v = _audio.SetScopedVolume(pv.GetInt32(), cur.VolumeScope, srcId, snap.Platform, cur.IgnoredSources, lang: cur.Language);
                        PostToBar(new { type = "volume", percent = v.Percent, muted = v.Muted });
                    }
                    break;

                case "toggleMute":
                    {
                        var cur = _settings.GetSnapshot();
                        var snap = _media.Latest;
                        string srcId = snap.HasTrack ? snap.SourceId : "bridge:embedded-hub";
                        var v = _audio.ToggleScopedMute(cur.VolumeScope, srcId, snap.Platform, cur.IgnoredSources, cur.Language);
                        PostToBar(new { type = "volume", percent = v.Percent, muted = v.Muted });
                    }
                    break;
            }
        }
        catch { }
    }

    private void PostToBar(object payload)
    {
        if (!_barReady || IsDisposed || _barWebView.CoreWebView2 == null) return;
        try
        {
            _barWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOpts));
        }
        catch { }
    }

    private void OnBridgeMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            if (type == "tabState")
            {
                var feed = JsonSerializer.Deserialize<BrowserTabFeed>(root.GetProperty("data").GetRawText(), JsonOpts);
                if (feed != null)
                {
                    feed.TabId = "embedded-hub";
                    feed.Browser = "embedded";
                    if (_media.UpdateBrowserFeed(feed))
                        _ = _media.PollOnceAsync();

                    if (root.TryGetProperty("lyrics", out var lyr) && lyr.ValueKind == JsonValueKind.Array)
                    {
                        var lines = JsonSerializer.Deserialize<System.Collections.Generic.List<LyricLine>>(lyr.GetRawText(), JsonOpts);
                        if (lines != null && lines.Count > 0 && !string.IsNullOrWhiteSpace(feed.Title))
                        {
                            string key = $"{feed.Artist.Trim().ToLowerInvariant()}::{feed.Title.Trim().ToLowerInvariant()}";
                            _lyrics.RegisterNativeLyrics(key, lines, "native");
                        }
                    }
                }
            }
        }
        catch { }
    }

    private void SyncHubWebViewProcesses()
    {
        try
        {
            if (IsDisposed || _hubEnv == null) return;
            var pids = new HashSet<int>();
            foreach (var info in _hubEnv.GetProcessInfos())
                pids.Add(info.ProcessId);
            if (_barWebView.CoreWebView2 != null)
                pids.Add((int)_barWebView.CoreWebView2.BrowserProcessId);
            if (_webView.CoreWebView2 != null)
                pids.Add((int)_webView.CoreWebView2.BrowserProcessId);
            _audio.UpdateOwnedWebViewProcesses("hub", pids);
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _audio.MarkEmbeddedHubOpen(false);
            _audio.UpdateOwnedWebViewProcesses("hub", Array.Empty<int>());
            _media.StateUpdated -= OnMediaStateUpdated;
            _blurTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private static string BuildInjectedBridgeScript(bool initialAdBlock)
    {
        string initFlag = initialAdBlock ? "true" : "false";
        return @"
        (function() {
          if (window.__pulseInjected) return;
          window.__pulseInjected = true;
          window.__pulseAdBlockEnabled = " + initFlag + @";

          // === Layer 2 Non-Intrusive AdBlock: stealth CSS + active ad skipper + enforcement cleanup ===
          // Note: Do NOT mutate ytInitialPlayerResponse / JSON.parse / Response.json / window.fetch —
          // YouTube's 2026 integrity check flags tampered adPlacements/adSlots and returns playabilityStatus=ERROR.
          const AD_HIDE_CSS = `
            ytd-enforcement-message-view-model,
            tp-yt-paper-dialog:has(ytd-enforcement-message-view-model),
            ytd-ad-slot-renderer, ytd-banner-promo-renderer, ytd-statement-banner-renderer,
            ytd-in-feed-ad-layout-renderer, ytd-promoted-sparkles-web-renderer,
            ytmusic-mealbar-promo-renderer, #masthead-ad, .ytd-merch-shelf-renderer,
            [data-testid='ad-slot'], [data-testid='ad-slot-container'] {
              display: none !important;
            }
            #player-ads, .ytp-ad-module, .ytp-ad-overlay-container {
              opacity: 0 !important;
              pointer-events: none !important;
            }
          `;

          window.__pulseSetAdBlock = function(on) {
            window.__pulseAdBlockEnabled = !!on;
            let st = document.getElementById('__pulse_adblock_css');
            if (window.__pulseAdBlockEnabled) {
              if (!st && (document.head || document.documentElement)) {
                st = document.createElement('style');
                st.id = '__pulse_adblock_css';
                st.textContent = AD_HIDE_CSS;
                (document.head || document.documentElement).appendChild(st);
              }
            } else if (st) {
              st.remove();
            }
          };

          if (document.head || document.documentElement) {
            window.__pulseSetAdBlock(window.__pulseAdBlockEnabled);
          } else {
            document.addEventListener('DOMContentLoaded', () => window.__pulseSetAdBlock(window.__pulseAdBlockEnabled), { once: true });
          }

          function dismissYtEnforcement() {
            if (!window.__pulseAdBlockEnabled) return false;
            let removed = false;
            try {
              document.querySelectorAll('ytd-enforcement-message-view-model').forEach(el => {
                removed = true;
                const dlg = el.closest('tp-yt-paper-dialog');
                try { (dlg || el).querySelector('button[aria-label=""Close""], button[aria-label=""Закрыть""], #dismiss-button button')?.click(); } catch {}
                try { (dlg || el).remove(); } catch {}
              });
              document.querySelectorAll('tp-yt-paper-dialog').forEach(dlg => {
                const txt = (dlg.textContent || '').toLowerCase();
                if (txt.includes('блокировщик рекламы') || txt.includes('проигрыватель будет заблокирован') ||
                    txt.includes('ad blockers are not allowed') || txt.includes('allow youtube ads')) {
                  removed = true;
                  try { dlg.querySelector('button[aria-label=""Close""], button[aria-label=""Закрыть""], #dismiss-button button')?.click(); } catch {}
                  try { dlg.remove(); } catch {}
                }
              });
              if (removed) {
                document.querySelectorAll('tp-yt-iron-overlay-backdrop').forEach(bd => { try { bd.remove(); } catch {} });
                if (document.body) document.body.style.overflow = '';
                if (document.documentElement) document.documentElement.style.overflow = '';
                const v = document.querySelector('video');
                if (v && v.paused && (location.pathname.startsWith('/watch') || location.hostname.includes('music.youtube'))) {
                  try { v.play().catch(() => {}); } catch {}
                }
              }
            } catch {}
            return removed;
          }

          setInterval(() => {
            if (!window.__pulseAdBlockEnabled) return;
            try {
              window.__pulseSetAdBlock(true);
              dismissYtEnforcement();
              const player = document.querySelector('#movie_player, ytmusic-player');
              const v = document.querySelector('video, audio');
              const isYtAd = !!(player && (player.classList.contains('ad-showing') || player.classList.contains('ad-interrupting')));
              const isSpotifyAd = !!(location.hostname.includes('spotify.com') &&
                (document.querySelector('[data-testid=""ad-slot-container""]') ||
                 /advertisement|реклама/i.test(document.querySelector('[data-testid=""now-playing-widget""]')?.textContent || '')));

              if (isYtAd || isSpotifyAd) {
                if (v) {
                  if (!v.dataset.pulseAdMuted) {
                    v.dataset.pulseAdMuted = v.muted ? '1' : '0';
                    v.muted = true;
                  }
                  if (isYtAd) {
                    try { v.playbackRate = 16; } catch {}
                    if (isFinite(v.duration) && v.duration > 0.25 && v.currentTime < v.duration - 0.2) {
                      try { v.currentTime = v.duration - 0.12; } catch {}
                    }
                  }
                }
                document.querySelectorAll('.ytp-ad-skip-button, .ytp-ad-skip-button-modern, .ytp-skip-ad-button, button[id^=""skip-button""], .ytp-ad-overlay-close-button')
                  .forEach(btn => { try { btn.click(); } catch {} });
              } else if (v && v.dataset.pulseAdMuted) {
                v.muted = v.dataset.pulseAdMuted === '1';
                delete v.dataset.pulseAdMuted;
                try { if (v.playbackRate > 4) v.playbackRate = 1; } catch {}
              }
            } catch {}
          }, 250);

          function detectPlatform() {
            const h = location.hostname;
            if (h.includes('music.youtube')) return ['ytmusic', 'YouTube Music'];
            if (h.includes('youtube.com')) return ['youtube', 'YouTube'];
            if (h.includes('music.yandex')) return ['yandex', 'Яндекс Музыка'];
            if (h.includes('spotify.com')) return ['spotify', 'Spotify'];
            if (h.includes('soundcloud.com')) return ['soundcloud', 'SoundCloud'];
            return ['browser', h];
          }

          function readQueue() {
            const list = [];
            try {
              if (location.hostname.includes('music.youtube')) {
                document.querySelectorAll('ytmusic-player-queue-item').forEach((el, idx) => {
                  if (idx > 45) return;
                  const title = el.querySelector('.song-title')?.textContent?.trim() || '';
                  const artist = el.querySelector('.byline')?.textContent?.trim() || '';
                  const dur = el.querySelector('.duration')?.textContent?.trim() || '';
                  const thumb = el.querySelector('img')?.src || '';
                  const selected = el.hasAttribute('selected') || el.getAttribute('play-button-state') === 'playing';
                  if (title) list.push({ index: idx, title, artist, durationText: dur, thumbnail: thumb, isCurrent: selected });
                });
              } else if (location.hostname.includes('youtube.com')) {
                document.querySelectorAll('ytd-playlist-panel-video-renderer').forEach((el, idx) => {
                  if (idx > 45) return;
                  const title = el.querySelector('#video-title')?.textContent?.trim() || '';
                  const artist = el.querySelector('#byline')?.textContent?.trim() || '';
                  const dur = el.querySelector('ytd-thumbnail-overlay-time-status-renderer #text, .badge-shape-wiz__text')?.textContent?.trim() || '';
                  const thumb = el.querySelector('img')?.src || '';
                  const selected = el.hasAttribute('selected');
                  if (title) list.push({ index: idx, title, artist, durationText: dur, thumbnail: thumb, isCurrent: selected });
                });
              } else if (location.hostname.includes('music.yandex')) {
                document.querySelectorAll('.d-track, [data-test-id=""track-item""]').forEach((el, idx) => {
                  if (idx > 45) return;
                  const title = el.querySelector('.d-track__title, [class*=""TrackName""]')?.textContent?.trim() || '';
                  const artist = el.querySelector('.d-track__artists, [class*=""Artist""]')?.textContent?.trim() || '';
                  const selected = el.classList.contains('d-track_playing') || el.getAttribute('aria-current') === 'true';
                  if (title) list.push({ index: idx, title, artist, durationText: '', thumbnail: '', isCurrent: selected });
                });
              }
            } catch {}
            return list;
          }

          let __cachedYtVid = '';
          let __cachedYtLyrics = null;
          let __fetchingYtVid = '';

          async function ensureYouTubeJson3Captions() {
            if (!location.hostname.includes('youtube.com')) return null;
            const vid = new URLSearchParams(location.search).get('v') || '';
            if (__cachedYtVid && vid !== __cachedYtVid) {
              __cachedYtVid = '';
              __cachedYtLyrics = null;
            }
            if (!vid) return null;
            if (vid === __cachedYtVid) return __cachedYtLyrics;
            if (vid === __fetchingYtVid) return null;

            const pr = document.querySelector('#movie_player')?.getPlayerResponse?.() || window.ytInitialPlayerResponse;
            if (pr?.videoDetails?.videoId && pr.videoDetails.videoId !== vid) return null;
            const tracks = pr?.captions?.playerCaptionsTracklistRenderer?.captionTracks;
            if (!tracks || tracks.length === 0) return null;

            const chosen =
              tracks.find(t => t.languageCode === 'ru' && t.kind !== 'asr') ||
              tracks.find(t => t.languageCode === 'en' && t.kind !== 'asr') ||
              tracks.find(t => t.kind !== 'asr') ||
              tracks.find(t => t.languageCode === 'ru') ||
              tracks.find(t => t.languageCode === 'en') ||
              tracks[0];
            if (!chosen?.baseUrl) return null;

            __fetchingYtVid = vid;
            try {
              const capUrl = new URL(chosen.baseUrl);
              capUrl.searchParams.set('fmt', 'json3');
              const r = await fetch(capUrl.toString());
              const rawText = (await r.text() || '').trimStart();
              const out = [];
              if (rawText.startsWith('{')) {
                const data = JSON.parse(rawText);
                for (const ev of (data?.events || [])) {
                  if (!ev.segs) continue;
                  const txt = ev.segs.map(s => s.utf8 || '').join('').replace(/\s+/g, ' ').trim();
                  if (!txt || txt === '[Music]' || txt === '[Музыка]' || txt === '♪') continue;
                  const startMs = Math.max(0, Math.round(ev.tStartMs || 0));
                  const endMs = startMs + Math.max(400, Math.round(ev.dDurationMs || 2800));
                  out.push({ startMs, endMs, text: txt });
                }
              } else if (rawText.includes('<text')) {
                const doc = new DOMParser().parseFromString(rawText, 'text/xml');
                const dec = document.createElement('textarea');
                doc.querySelectorAll('text').forEach((node) => {
                  const s = parseFloat(node.getAttribute('start') || '0');
                  const d = parseFloat(node.getAttribute('dur') || '2.8');
                  dec.innerHTML = node.textContent || '';
                  const txt = dec.value.replace(/\s+/g, ' ').trim();
                  if (!txt || txt === '[Music]' || txt === '[Музыка]' || txt === '♪') return;
                  const startMs = Math.max(0, Math.round(s * 1000));
                  const endMs = startMs + Math.max(400, Math.round(d * 1000));
                  out.push({ startMs, endMs, text: txt });
                });
              }
              if (out.length > 0) {
                __cachedYtVid = vid;
                __cachedYtLyrics = out;
                return __cachedYtLyrics;
              }
              return null;
            } catch {
              return null;
            } finally {
              if (__fetchingYtVid === vid) __fetchingYtVid = '';
            }
          }

          function readNativeCaptions() {
            try {
              if (__cachedYtLyrics && __cachedYtLyrics.length > 0) return __cachedYtLyrics;
              const v = document.querySelector('video, audio');
              if (v && v.textTracks && v.textTracks.length > 0) {
                for (const track of v.textTracks) {
                  if (track.cues && track.cues.length > 0) {
                    const out = [];
                    for (const cue of track.cues) {
                      const txt = (cue.text || '').replace(/<[^>]+>/g, '').trim();
                      if (txt) out.push({ startMs: Math.round(cue.startTime * 1000), endMs: Math.round(cue.endTime * 1000), text: txt });
                    }
                    if (out.length > 0) return out;
                  }
                }
              }
            } catch {}
            return null;
          }

          // 5-Band Web Audio Equalizer
          let __eqCtx = null, __eqPre = null, __eqFilters = null, __eqBoundEl = null;
          window.__pulseApplyEq = function(eq) {
            try {
              const media = document.querySelector('video, audio');
              if (!media || !eq) return;
              if (!__eqCtx && !eq.enabled) return;
              if (!__eqCtx) {
                const AC = window.AudioContext || window.webkitAudioContext;
                __eqCtx = new AC();
                __eqPre = __eqCtx.createGain();
                const freqs = [60, 230, 910, 3600, 14000];
                const types = ['lowshelf', 'peaking', 'peaking', 'peaking', 'highshelf'];
                __eqFilters = freqs.map((f, idx) => {
                  const flt = __eqCtx.createBiquadFilter();
                  flt.type = types[idx];
                  flt.frequency.value = f;
                  flt.Q.value = 1.0;
                  return flt;
                });
                __eqPre.connect(__eqFilters[0]);
                for (let i = 0; i < __eqFilters.length - 1; i++) __eqFilters[i].connect(__eqFilters[i + 1]);
                __eqFilters[__eqFilters.length - 1].connect(__eqCtx.destination);
              }
              if (__eqBoundEl !== media) {
                try {
                  const src = __eqCtx.createMediaElementSource(media);
                  src.connect(__eqPre);
                  __eqBoundEl = media;
                } catch {}
              }
              if (__eqCtx.state === 'suspended') __eqCtx.resume().catch(() => {});
              const gains = eq.enabled ? (eq.gains || [0,0,0,0,0]) : [0,0,0,0,0];
              const preDb = eq.enabled ? (eq.preampDb || 0) : 0;
              __eqPre.gain.value = Math.pow(10, preDb / 20);
              __eqFilters.forEach((flt, i) => { flt.gain.value = gains[i] || 0; });
            } catch {}
          };

          function parseClockSec(str) {
            if (!str || typeof str !== 'string') return null;
            const clean = str.trim();
            if (!clean || clean.startsWith('-')) return null;
            const m = clean.match(/^(?:(\d{1,2}):)?(\d{1,2}):(\d{2})$/);
            if (!m) return null;
            const h = parseInt(m[1] || '0', 10);
            const mins = parseInt(m[2], 10);
            const sec = parseInt(m[3], 10);
            if (isNaN(h) || isNaN(mins) || isNaN(sec) || sec >= 60) return null;
            return h * 3600 + mins * 60 + sec;
          }

          function getBestMediaElement() {
            const all = Array.from(document.querySelectorAll('video, audio'));
            if (all.length === 0) return null;
            return all.find(m => !m.paused && !m.ended && m.readyState > 0 && isFinite(m.duration) && m.duration > 1)
              || all.find(m => m.currentTime > 0 && isFinite(m.duration) && m.duration > 1)
              || all.find(m => isFinite(m.duration) && m.duration > 1)
              || all[0];
          }

          function readDomTimeline(platform, isAdActive) {
            if (isAdActive) return { cur: null, dur: null };
            try {
              if (platform === 'ytmusic') {
                const info = document.querySelector('ytmusic-player-bar #left-controls .time-info, ytmusic-player-bar .time-info')?.textContent || '';
                const parts = info.split('/').map(s => parseClockSec(s));
                if (parts.length >= 2 && parts[0] !== null && parts[1] !== null && parts[1] > 1) {
                  return { cur: parts[0], dur: parts[1] };
                }
                const bar = document.querySelector('ytmusic-player-bar #progress-bar');
                if (bar) {
                  const max = parseFloat(bar.getAttribute('aria-valuemax') || bar.getAttribute('max') || '0');
                  const now = parseFloat(bar.getAttribute('aria-valuenow') || bar.getAttribute('value') || '0');
                  if (isFinite(max) && max > 1) return { cur: isFinite(now) ? Math.max(0, now) : 0, dur: max };
                }
              } else if (platform === 'youtube') {
                const cTxt = document.querySelector('.ytp-time-current')?.textContent || '';
                const dTxt = document.querySelector('.ytp-time-duration')?.textContent || '';
                const cur = parseClockSec(cTxt);
                const dur = parseClockSec(dTxt);
                if (dur !== null && dur > 1) return { cur: cur ?? 0, dur };
              } else if (platform === 'yandex') {
                const cEl = document.querySelector('[data-test-id=""TIMECODE_CURRENT""], .progress__left');
                const dEl = document.querySelector('[data-test-id=""TIMECODE_DURATION""], .progress__right');
                if (cEl && dEl) {
                  const cur = parseClockSec(cEl.textContent);
                  const dur = parseClockSec(dEl.textContent);
                  if (dur !== null && dur > 1) return { cur: cur ?? 0, dur };
                }
                const tcNodes = Array.from(document.querySelectorAll('[class*=""ChangeTimecode_timecode""], [class*=""Timecode_""]'))
                  .map(n => parseClockSec(n.textContent)).filter(v => v !== null);
                if (tcNodes.length >= 2 && tcNodes[1] > 1) {
                  return { cur: tcNodes[0], dur: tcNodes[1] };
                }
                const slider = document.querySelector('[class*=""PlayerBar""] input[type=""range""][aria-valuemax], [class*=""PlayerBar""] [role=""slider""][aria-valuemax]');
                if (slider) {
                  const max = parseFloat(slider.getAttribute('aria-valuemax') || '0');
                  const now = parseFloat(slider.getAttribute('aria-valuenow') || slider.value || '0');
                  if (isFinite(max) && max > 15 && max < 36000) return { cur: isFinite(now) ? Math.max(0, now) : 0, dur: max };
                }
              }
            } catch {}
            return { cur: null, dur: null };
          }

          function triggerYtmQueueItemPlay(el) {
            if (!el) return;
            try { el.scrollIntoView({ block: 'nearest' }); } catch {}
            ['mouseenter', 'mouseover', 'mousemove'].forEach(ev => {
              try { el.dispatchEvent(new MouseEvent(ev, { bubbles: true })); } catch {}
            });
            const playHost = el.querySelector('#play-button, ytmusic-play-button-renderer');
            const innerBtn = playHost?.querySelector('button, tp-yt-paper-icon-button, #button, .icon, [role=""button""]');
            const clickTarget = innerBtn || playHost || el.querySelector('.thumbnail-overlay, a');
            if (clickTarget) clickTarget.click();
            else el.click();

            setTimeout(() => {
              const isSelected = el.hasAttribute('selected') || el.getAttribute('play-button-state') === 'playing';
              if (!isSelected) {
                try { el.dispatchEvent(new MouseEvent('dblclick', { bubbles: true, cancelable: true, view: window })); } catch {}
              }
            }, 90);
          }

          window.__pulseCmd = function(action, val) {
            const v = getBestMediaElement();
            if (action === 'playPause') {
              const btn = document.querySelector('#play-pause-button, .ytp-play-button, button[data-testid=""control-button-playpause""], button[aria-label*=""Play""], button[aria-label*=""Pause""], button[aria-label*=""Пауза""], button[aria-label*=""Играть""]');
              if (btn) btn.click(); else if (v) v.paused ? v.play() : v.pause();
            } else if (action === 'next') {
              document.querySelector('.next-button, .ytp-next-button, button[data-testid=""control-button-skip-forward""], button[aria-label*=""Next""], button[aria-label*=""Следующий""]')?.click();
            } else if (action === 'prev') {
              document.querySelector('.previous-button, .ytp-prev-button, button[data-testid=""control-button-skip-back""], button[aria-label*=""Previous""], button[aria-label*=""Предыдущий""]')?.click();
            } else if (action === 'seek' && v && typeof val === 'number') {
              v.currentTime = val;
            } else if (action === 'playQueueIndex' && typeof val === 'number') {
              if (location.hostname.includes('music.youtube')) {
                const items = document.querySelectorAll('ytmusic-player-queue-item');
                const el = items[val];
                triggerYtmQueueItemPlay(el);
              } else if (location.hostname.includes('youtube.com')) {
                const items = document.querySelectorAll('ytd-playlist-panel-video-renderer');
                const el = items[val];
                if (el) el.querySelector('a#wc-endpoint, a#thumbnail, #video-title')?.click();
              } else if (location.hostname.includes('music.yandex')) {
                const items = document.querySelectorAll('.d-track, [data-test-id=""track-item""]');
                const el = items[val];
                if (el) el.querySelector('button[data-test-id*=""PLAY""], button, [role=""button""], .d-track__title')?.click();
              }
            }
            schedulePulsePush(80);
            setTimeout(() => schedulePulsePush(20), 420);
          };

          let __pulsePushTimer = null;
          let __pulseObservedBar = null;
          function schedulePulsePush(delay = 80) {
            clearTimeout(__pulsePushTimer);
            __pulsePushTimer = setTimeout(() => { void pushPulseState(); }, delay);
          }
          function attachBarObserver() {
            const bar = document.querySelector('ytmusic-player-bar, #movie_player, [class*=""PlayerBar""]');
            if (bar && bar !== __pulseObservedBar && typeof MutationObserver !== 'undefined') {
              __pulseObservedBar = bar;
              new MutationObserver(() => schedulePulsePush(75))
                .observe(bar, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ['src', 'title'] });
            }
          }
          ['loadedmetadata', 'durationchange', 'play', 'playing', 'pause', 'ended', 'seeked', 'emptied'].forEach(evName => {
            document.addEventListener(evName, () => schedulePulsePush(60), true);
          });

          async function pushPulseState() {
            try {
              attachBarObserver();
              await ensureYouTubeJson3Captions();
              const [platform, platformLabel] = detectPlatform();
              const ms = navigator.mediaSession?.metadata;
              const v = getBestMediaElement();
              let title = ms?.title || '';
              let artist = ms?.artist || '';
              let album = ms?.album || '';
              let thumb = ms?.artwork?.[ms.artwork.length - 1]?.src || '';

              if (platform === 'ytmusic') {
                const domTitle = document.querySelector('ytmusic-player-bar .title')?.textContent?.trim() || '';
                const domArtistRaw = document.querySelector('ytmusic-player-bar .byline a')?.textContent?.trim()
                  || (document.querySelector('ytmusic-player-bar .byline')?.textContent?.split('•')[0]?.trim() || '');
                const rawBarImg = document.querySelector('ytmusic-player-bar img.image')?.src || '';
                const selQueueImg = document.querySelector('ytmusic-player-queue-item[selected] img')?.src || '';
                const domThumb = (rawBarImg && !rawBarImg.startsWith('data:image/gif'))
                  ? rawBarImg
                  : ((selQueueImg && !selQueueImg.startsWith('data:image/gif')) ? selQueueImg : '');
                if (domTitle) {
                  const sameTitle = title && (domTitle.toLowerCase() === title.toLowerCase());
                  title = domTitle;
                  if (!sameTitle || !artist) artist = domArtistRaw || artist;
                  if (!sameTitle) album = '';
                  thumb = sameTitle ? (domThumb || thumb) : (domThumb || '');
                }
              }
              if (!title) return;

              const player = document.querySelector('#movie_player, ytmusic-player');
              const isAdActive = !!(player && (player.classList.contains('ad-showing') || player.classList.contains('ad-interrupting'))) ||
                !!(platform === 'spotify' && (document.querySelector('[data-testid=""ad-slot-container""]') || /advertisement|реклама/i.test(document.querySelector('[data-testid=""now-playing-widget""]')?.textContent || '')));

              let category = '';
              let isMusic = null;
              if (platform === 'ytmusic' || platform === 'yandex' || platform === 'spotify' || platform === 'soundcloud') {
                category = 'Music';
                isMusic = true;
              } else if (platform === 'youtube') {
                if (location.pathname.startsWith('/shorts/')) {
                  category = 'Shorts';
                  isMusic = false;
                } else {
                  const vid = new URLSearchParams(location.search).get('v') || '';
                  const pr = document.querySelector('#movie_player')?.getPlayerResponse?.() || window.ytInitialPlayerResponse;
                  const prMatches = !pr?.videoDetails?.videoId || !vid || pr.videoDetails.videoId === vid;
                  category = (prMatches ? pr?.microformat?.playerMicroformatRenderer?.category : '') ||
                    document.querySelector('meta[itemprop=""genre""]')?.getAttribute('content') || '';
                  const hasMusicCard = !!document.querySelector('ytd-structured-description-content-renderer yt-video-attribute-view-model, ytd-structured-description-content-renderer ytd-horizontal-card-list-renderer, #structured-description [section-identifier=""music""]');
                  const isMix = /[?&]list=RD|[?&]start_radio=1/i.test(location.search);
                  const hasSongTag = /(official\s*(music\s*)?video|official\s*audio|\bmv\b|\bm\/v\b|lyric|feat\.|ft\.|remix|nightcore|slowed|reverb|cover|rus\s*sub|vocaloid|kasane\s*teto|hatsune\s*miku|\bost\b)/i.test(title) || /-\s*topic$|vevo$/i.test(artist);
                  const isCatMusic = /music|музык/i.test(category);
                  if (isCatMusic || hasMusicCard || isMix || hasSongTag) isMusic = true;
                  else if (category) isMusic = false;
                }
              }

              const domTl = readDomTimeline(platform, isAdActive);
              let rawPos = v && isFinite(v.currentTime) ? v.currentTime : 0;
              let rawDur = v && isFinite(v.duration) ? v.duration : 0;
              if (domTl.dur !== null && domTl.dur > 1) {
                const durMismatch = rawDur <= 1 || Math.abs(rawDur - domTl.dur) > 2.5;
                const posMismatch = domTl.cur !== null && Math.abs(rawPos - domTl.cur) > 3.5;
                if (durMismatch || posMismatch || (rawPos <= 0.2 && (domTl.cur || 0) > 1.0)) {
                  rawDur = domTl.dur;
                  rawPos = domTl.cur ?? 0;
                }
              }
              const ended = !!(v && v.ended) || (rawDur > 2 && domTl.cur !== null && domTl.cur >= rawDur);
              let isPlayingNow = v ? (!v.paused && !v.ended) : (navigator.mediaSession?.playbackState === 'playing');
              if (ended) {
                isPlayingNow = false;
                if (rawDur > 0) rawPos = rawDur;
              } else if (rawDur > 0) {
                rawPos = Math.max(0, Math.min(rawPos, rawDur));
              }

              const payload = {
                type: 'tabState',
                data: {
                  tabId: 'embedded-hub',
                  browser: 'embedded',
                  platform,
                  platformLabel,
                  title,
                  artist,
                  album,
                  thumbnailUrl: thumb,
                  pageUrl: location.href,
                  playlistTitle: document.querySelector('ytmusic-player-queue #title, ytd-playlist-panel-renderer #title, ytd-playlist-panel-renderer .title, .queue-title')?.textContent?.trim() || '',
                  category,
                  isMusic,
                  isPlaying: isPlayingNow,
                  isAd: isAdActive,
                  positionSec: rawPos,
                  durationSec: rawDur,
                  queue: readQueue()
                },
                lyrics: isAdActive ? null : readNativeCaptions()
              };
              window.chrome.webview.postMessage(payload);
            } catch {}
          }

          schedulePulsePush(100);
          setInterval(() => { void pushPulseState(); }, 450);
        })();
        ";
    }
}
