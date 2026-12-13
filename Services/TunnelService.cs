using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PulseOverlay.Services;

public sealed class TunnelState
{
    public bool Active { get; set; }
    public string Status { get; set; } = "idle"; // idle | downloading | starting | connected | error
    public string Provider { get; set; } = ""; // cloudflared | frp | ssh
    public string PublicHttpUrl { get; set; } = "";
    public string PublicWsUrl { get; set; } = "";
    public string StatusText { get; set; } = "";
}

/// <summary>
/// Exposes the local Jam Room (127.0.0.1:BridgePort) to friends on the internet
/// via Cloudflare Quick Tunnel, user's FRP (frpc.exe + frpc.toml/ini), or built-in OpenSSH.
/// </summary>
public sealed class TunnelService : IDisposable
{
    private const string CloudflaredDownloadUrl =
        "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";

    private static readonly Regex CloudflareUrlRx =
        new(@"https://[a-z0-9-]+\.trycloudflare\.com", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LhrUrlRx =
        new(@"https://[a-z0-9-]+\.lhr\.life", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _appDataDir;
    private readonly string _cloudflaredPath;
    private Process? _proc;
    private CancellationTokenSource? _cts;

    public TunnelState State { get; private set; } = new();
    public event Action<TunnelState>? StateChanged;

    public TunnelService(string appDataDir)
    {
        _appDataDir = appDataDir;
        string binDir = Path.Combine(appDataDir, "bin");
        Directory.CreateDirectory(binDir);
        _cloudflaredPath = Path.Combine(binDir, "cloudflared.exe");
    }

    public async Task StartAsync(int localPort, string provider, OverlaySettings settings)
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        string lang = settings.Language;

        try
        {
            if (provider == "frp")
            {
                await StartFrpTunnelAsync(localPort, settings, ct);
                return;
            }
            if (provider == "ssh")
            {
                await StartSshTunnelAsync(localPort, lang, ct);
                return;
            }

            if (!File.Exists(_cloudflaredPath))
            {
                SetState("downloading", "cloudflared", "", "",
                    AppStrings.T(lang,
                        "Скачивание cloudflared (~35 МБ) для безопасного туннеля…",
                        "Downloading cloudflared (~35 MB) for secure tunnel…"));
                bool ok = await DownloadCloudflaredAsync(lang, ct);
                if (!ok)
                {
                    SetState("starting", "ssh", "", "",
                        AppStrings.T(lang,
                            "Переключение на встроенный SSH-туннель…",
                            "Switching to built-in SSH tunnel…"));
                    await StartSshTunnelAsync(localPort, lang, ct);
                    return;
                }
            }

            await StartCloudflaredAsync(localPort, lang, ct);
        }
        catch (OperationCanceledException)
        {
            SetState("idle", "", "", "", "");
        }
        catch (Exception ex)
        {
            SetState("error", provider, "", "",
                AppStrings.T(lang, $"Ошибка туннеля: {ex.Message}", $"Tunnel error: {ex.Message}"));
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _cts = null;
        KillProc();
        SetState("idle", "", "", "", "");
    }

    private async Task StartFrpTunnelAsync(int localPort, OverlaySettings s, CancellationToken ct)
    {
        string lang = s.Language;
        string exe = (s.FrpExePath ?? "").Trim();
        string cfg = (s.FrpConfigPath ?? "").Trim();
        if (!File.Exists(exe))
        {
            SetState("error", "frp", "", "", AppStrings.T(lang, $"Не найден frpc.exe: {exe}", $"frpc.exe not found: {exe}"));
            return;
        }
        if (!File.Exists(cfg))
        {
            SetState("error", "frp", "", "", AppStrings.T(lang, $"Не найден конфиг FRP: {cfg}", $"FRP config not found: {cfg}"));
            return;
        }

        string raw = (await File.ReadAllTextAsync(cfg, ct)).TrimStart('\uFEFF');
        bool isIni = cfg.EndsWith(".ini", StringComparison.OrdinalIgnoreCase);
        var built = BuildIsolatedFrpToml(raw, isIni, localPort, s);
        if (!string.IsNullOrWhiteSpace(built.Error))
        {
            SetState("error", "frp", "", "", built.Error);
            return;
        }

        string pulseToml = Path.Combine(_appDataDir, "frpc_pulse.toml");
        await File.WriteAllTextAsync(pulseToml, built.Toml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
        SetState("starting", "frp", "", "",
            AppStrings.T(lang,
                $"Запуск FRP туннеля → {built.PublicHost}:{built.RemotePort}…",
                $"Starting FRP tunnel → {built.PublicHost}:{built.RemotePort}…"));

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"-c \"{pulseToml}\"",
            WorkingDirectory = Path.GetDirectoryName(exe) ?? _appDataDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var proc = new Process { StartInfo = psi };
        _proc = proc;

        if (!proc.Start())
        {
            SetState("error", "frp", "", "", AppStrings.T(lang, "Не удалось запустить frpc.exe.", "Failed to start frpc.exe."));
            return;
        }

        string httpUrl = $"http://{built.PublicHost}:{built.RemotePort}";
        string wsUrl = $"ws://{built.PublicHost}:{built.RemotePort}/jam";
        string lastLine = "";

        void OnLine(string? rawLine)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) return;
            string line = Regex.Replace(rawLine, @"\x1B\[[0-9;]*[A-Za-z]", "").Trim();
            if (string.IsNullOrEmpty(line)) return;
            lastLine = line;

            if (line.Contains("start proxy success", StringComparison.OrdinalIgnoreCase))
            {
                SetState("connected", "frp", httpUrl, wsUrl,
                    AppStrings.T(lang,
                        $"FRP туннель активен ({built.PublicHost}:{built.RemotePort})",
                        $"FRP tunnel active ({built.PublicHost}:{built.RemotePort})"));
            }
            else if (line.Contains("port already used", StringComparison.OrdinalIgnoreCase))
            {
                SetState("error", "frp", "", "",
                    AppStrings.T(lang,
                        $"Порт {built.RemotePort} уже занят на FRP-сервере. Укажите другой внешний порт.",
                        $"Port {built.RemotePort} is already in use on the FRP server. Specify another remote port."));
            }
            else if (line.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                SetState("error", "frp", "", "",
                    AppStrings.T(lang,
                        $"Прокси для порта {built.RemotePort} уже зарегистрирован на FRP-сервере.",
                        $"Proxy for port {built.RemotePort} is already registered on the FRP server."));
            }
            else if (line.Contains("login to server failed", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("authorization failed", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("token in login", StringComparison.OrdinalIgnoreCase))
            {
                SetState("error", "frp", "", "",
                    AppStrings.T(lang,
                        $"Ошибка авторизации/подключения к FRP: {line}",
                        $"FRP authentication/connection error: {line}"));
            }
        }

        var outTask = ReadStreamAsync(proc.StandardOutput, OnLine, ct);
        var errTask = ReadStreamAsync(proc.StandardError, OnLine, ct);
        _ = MonitorFrpProcessAsync(proc, outTask, errTask, () => lastLine, lang, ct);
    }

    private async Task MonitorFrpProcessAsync(Process proc, Task outTask, Task errTask, Func<string> getLastLine, string lang, CancellationToken ct)
    {
        try
        {
            await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (_proc == proc && State.Status != "idle" && State.Status != "error")
            {
                string detail = getLastLine();
                string msg = string.IsNullOrWhiteSpace(detail)
                    ? AppStrings.T(lang, $"frpc.exe завершился (код {proc.ExitCode}).", $"frpc.exe exited (code {proc.ExitCode}).")
                    : AppStrings.T(lang, $"frpc.exe завершился: {detail}", $"frpc.exe exited: {detail}");
                SetState("error", "frp", "", "", msg);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    internal static (string Toml, string PublicHost, int RemotePort, string Error) BuildIsolatedFrpToml(
        string raw, bool isIni, int localPort, OverlaySettings s)
        => BuildIsolatedFrpToml(raw, isIni, localPort, s, null, "pulse_jam");

    internal static (string Toml, string PublicHost, int RemotePort, string Error) BuildIsolatedFrpToml(
        string raw, bool isIni, int localPort, OverlaySettings s, int? overrideRemotePort, string proxyPrefix)
    {
        string lang = s.Language;
        int defaultRemote = s.FrpRemotePort is >= 1 and <= 65535 ? s.FrpRemotePort : localPort;
        int remotePort = overrideRemotePort is >= 1 and <= 65535 ? overrideRemotePort.Value : defaultRemote;

        if (!isIni)
        {
            var mAddr = Regex.Match(raw, @"^\s*serverAddr\s*=\s*[""']([^""']+)[""']", RegexOptions.Multiline);
            string addr = mAddr.Success ? mAddr.Groups[1].Value.Trim() : "";
            if (string.IsNullOrWhiteSpace(addr))
                return ("", "", remotePort, AppStrings.T(lang, "В конфиге FRP не найден serverAddr.", "serverAddr not found in FRP config."));

            // Detect port clash with user's existing Minecraft/other proxies in frpc.toml
            if (Regex.IsMatch(raw, $@"^\s*remotePort\s*=\s*{remotePort}\b", RegexOptions.Multiline))
            {
                return ("", "", remotePort,
                    AppStrings.T(lang,
                        $"Порт {remotePort} уже используется в основном frpc.toml (например, Minecraft). Укажите свободный внешний порт для Джем-комнаты (по умолчанию 38451).",
                        $"Port {remotePort} is already used in main frpc.toml (e.g. Minecraft). Specify a free remote port for Jam Room (default 38451)."));
            }

            // Preserve all global/client/auth/transport/user TOML headers before [[proxies]] / [[visitors]],
            // stripping only [webServer]/[admin]/log.* so a second frpc.exe never collides with Minecraft's frpc.
            var sb = new StringBuilder();
            bool skipSection = false;
            foreach (string origLine in raw.Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = origLine.Trim();
                if (trimmed.StartsWith("[[proxies]]", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("[[visitors]]", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("[proxies", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("[visitors", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (trimmed.StartsWith("[", StringComparison.Ordinal))
                {
                    skipSection = trimmed.StartsWith("[webServer", StringComparison.OrdinalIgnoreCase) ||
                                  trimmed.StartsWith("[admin", StringComparison.OrdinalIgnoreCase) ||
                                  trimmed.StartsWith("[log", StringComparison.OrdinalIgnoreCase);
                }

                if (skipSection) continue;

                if (trimmed.StartsWith("webServer.", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("admin.", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("log.", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                sb.Append(origLine).Append('\n');
            }

            sb.Append('\n')
              .Append("[[proxies]]\n")
              .Append($"name = \"{proxyPrefix}_{remotePort}\"\n")
              .Append("type = \"tcp\"\n")
              .Append("localIP = \"127.0.0.1\"\n")
              .Append($"localPort = {localPort}\n")
              .Append($"remotePort = {remotePort}\n");

            string publicHost = string.IsNullOrWhiteSpace(s.FrpPublicHost) ? addr : s.FrpPublicHost.Trim();
            return (sb.ToString(), publicHost, remotePort, "");
        }
        else
        {
            var mAddr = Regex.Match(raw, @"^\s*server_addr\s*=\s*([^\r\n#;]+)", RegexOptions.Multiline);
            string addr = mAddr.Success ? mAddr.Groups[1].Value.Trim().Trim('"', '\'') : "";
            if (string.IsNullOrWhiteSpace(addr))
                return ("", "", remotePort, AppStrings.T(lang, "В конфиге frpc.ini не найден server_addr.", "server_addr not found in frpc.ini."));

            if (Regex.IsMatch(raw, $@"^\s*remote_port\s*=\s*{remotePort}\b", RegexOptions.Multiline))
            {
                return ("", "", remotePort,
                    AppStrings.T(lang,
                        $"Порт {remotePort} уже используется в основном frpc.ini. Укажите свободный внешний порт (по умолчанию 38451).",
                        $"Port {remotePort} is already used in main frpc.ini. Specify a free remote port (default 38451)."));
            }

            int port = 7000;
            var mPort = Regex.Match(raw, @"^\s*server_port\s*=\s*(\d+)", RegexOptions.Multiline);
            if (mPort.Success && int.TryParse(mPort.Groups[1].Value, out int p)) port = p;

            var mTok = Regex.Match(raw, @"^\s*token\s*=\s*([^\r\n#;]+)", RegexOptions.Multiline);
            string tok = mTok.Success ? mTok.Groups[1].Value.Trim().Trim('"', '\'') : "";

            var mUser = Regex.Match(raw, @"^\s*user\s*=\s*([^\r\n#;]+)", RegexOptions.Multiline);
            string user = mUser.Success ? mUser.Groups[1].Value.Trim().Trim('"', '\'') : "";

            var mTls = Regex.Match(raw, @"^\s*tls_enable\s*=\s*(true|1)", RegexOptions.Multiline | RegexOptions.IgnoreCase);

            var sb = new StringBuilder();
            sb.Append($"serverAddr = \"{addr}\"\n")
              .Append($"serverPort = {port}\n");
            if (!string.IsNullOrWhiteSpace(user))
                sb.Append($"user = \"{user}\"\n");
            if (!string.IsNullOrWhiteSpace(tok))
                sb.Append("auth.method = \"token\"\n").Append($"auth.token = \"{tok}\"\n");
            if (mTls.Success)
                sb.Append("transport.tls.enable = true\n");

            sb.Append('\n')
              .Append("[[proxies]]\n")
              .Append($"name = \"{proxyPrefix}_{remotePort}\"\n")
              .Append("type = \"tcp\"\n")
              .Append("localIP = \"127.0.0.1\"\n")
              .Append($"localPort = {localPort}\n")
              .Append($"remotePort = {remotePort}\n");

            string publicHost = string.IsNullOrWhiteSpace(s.FrpPublicHost) ? addr : s.FrpPublicHost.Trim();
            return (sb.ToString(), publicHost, remotePort, "");
        }
    }

    private async Task<bool> DownloadCloudflaredAsync(string lang, CancellationToken ct)
    {
        string tmp = _cloudflaredPath + ".tmp";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            using var resp = await http.GetAsync(CloudflaredDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return false;

            long total = resp.Content.Headers.ContentLength ?? -1;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using (var dst = File.Create(tmp))
            {
                byte[] buf = new byte[64 * 1024];
                long readTotal = 0;
                int n;
                var lastUi = DateTime.UtcNow;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    readTotal += n;
                    if ((DateTime.UtcNow - lastUi).TotalMilliseconds >= 350)
                    {
                        lastUi = DateTime.UtcNow;
                        double mb = readTotal / (1024.0 * 1024.0);
                        string msg = total > 0
                            ? AppStrings.T(lang, $"Скачивание cloudflared: {mb:F1} / {total / (1024.0 * 1024.0):F1} МБ", $"Downloading cloudflared: {mb:F1} / {total / (1024.0 * 1024.0):F1} MB")
                            : AppStrings.T(lang, $"Скачивание cloudflared: {mb:F1} МБ", $"Downloading cloudflared: {mb:F1} MB");
                        SetState("downloading", "cloudflared", "", "", msg);
                    }
                }
            }

            File.Move(tmp, _cloudflaredPath, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    private async Task StartCloudflaredAsync(int localPort, string lang, CancellationToken ct)
    {
        SetState("starting", "cloudflared", "", "",
            AppStrings.T(lang, "Подключение к Cloudflare Quick Tunnel…", "Connecting to Cloudflare Quick Tunnel…"));

        var psi = new ProcessStartInfo
        {
            FileName = _cloudflaredPath,
            Arguments = $"tunnel --no-autoupdate --url http://127.0.0.1:{localPort}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _proc = proc;
        proc.Exited += (_, _) =>
        {
            if (_proc == proc && State.Status != "idle")
                SetState("error", "cloudflared", "", "", AppStrings.T(lang, "Туннель закрылся.", "Tunnel closed."));
        };

        if (!proc.Start())
        {
            SetState("error", "cloudflared", "", "", AppStrings.T(lang, "Не удалось запустить cloudflared.", "Failed to start cloudflared."));
            return;
        }

        void OnLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var m = CloudflareUrlRx.Match(line);
            if (m.Success)
            {
                string httpUrl = m.Value.TrimEnd('/');
                string wsUrl = "wss://" + httpUrl["https://".Length..] + "/jam";
                SetState("connected", "cloudflared", httpUrl, wsUrl,
                    AppStrings.T(lang, "Публичный доступ активен (Cloudflare)", "Public URL active (Cloudflare)"));
            }
        }

        _ = ReadStreamAsync(proc.StandardError, OnLine, ct);
        _ = ReadStreamAsync(proc.StandardOutput, OnLine, ct);
        await Task.Delay(1, ct);
    }

    private async Task StartSshTunnelAsync(int localPort, string lang, CancellationToken ct)
    {
        SetState("starting", "ssh", "", "",
            AppStrings.T(lang, "Подключение через SSH-туннель (localhost.run)…", "Connecting via SSH tunnel (localhost.run)…"));

        var psi = new ProcessStartInfo
        {
            FileName = "ssh.exe",
            Arguments = $"-T -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o ExitOnForwardFailure=yes -o ServerAliveInterval=25 -R 80:127.0.0.1:{localPort} nokey@localhost.run",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _proc = proc;
        proc.Exited += (_, _) =>
        {
            if (_proc == proc && State.Status != "idle")
                SetState("error", "ssh", "", "", AppStrings.T(lang, "SSH-туннель закрылся.", "SSH tunnel closed."));
        };

        if (!proc.Start())
        {
            SetState("error", "ssh", "", "", AppStrings.T(lang, "Не удалось запустить ssh.exe.", "Failed to start ssh.exe."));
            return;
        }

        void OnLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var m = LhrUrlRx.Match(line);
            if (m.Success)
            {
                string httpUrl = m.Value.TrimEnd('/');
                string wsUrl = "wss://" + httpUrl["https://".Length..] + "/jam";
                SetState("connected", "ssh", httpUrl, wsUrl,
                    AppStrings.T(lang, "Публичный доступ активен (localhost.run)", "Public URL active (localhost.run)"));
            }
        }

        _ = ReadStreamAsync(proc.StandardOutput, OnLine, ct);
        _ = ReadStreamAsync(proc.StandardError, OnLine, ct);
        await Task.Delay(1, ct);
    }

    private static async Task ReadStreamAsync(StreamReader reader, Action<string?> onLine, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync();
                if (line == null) break;
                onLine(line);
            }
        }
        catch { }
    }

    private void SetState(string status, string provider, string httpUrl, string wsUrl, string text)
    {
        State = new TunnelState
        {
            Active = status == "connected",
            Status = status,
            Provider = provider,
            PublicHttpUrl = httpUrl,
            PublicWsUrl = wsUrl,
            StatusText = text
        };
        StateChanged?.Invoke(State);
    }

    private void KillProc()
    {
        var p = _proc;
        _proc = null;
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        try { p.Dispose(); } catch { }
    }

    public void Dispose() => Stop();
}
