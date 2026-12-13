using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace PulseOverlay.Services;

public sealed class OverlaySettings
{
    // Sources & Filtering
    public string PreferredSource { get; set; } = "auto";
    public string VolumeScope { get; set; } = "player"; // player | master
    public bool MusicOnlyFilter { get; set; } = true;
    public List<string> IgnoredSources { get; set; } = new() { "discord.exe", "zoom.exe", "teams.exe", "msedge.exe" };

    // Appearance & Animations
    public string Preset { get; set; } = "island"; // island | glass | vinyl | minimal
    public bool AdaptiveColors { get; set; } = true;
    public string AccentColor { get; set; } = "#7c5cff";
    public double IdleOpacity { get; set; } = 0.90;
    public double HoverOpacity { get; set; } = 0.98;
    public int BlurStrength { get; set; } = 22;
    public int CornerRadius { get; set; } = 24;
    public double Scale { get; set; } = 1.0;
    public string VisualizerStyle { get; set; } = "bars"; // bars | wave | glow | off
    public double VisualizerSensitivity { get; set; } = 1.35;
    public int TargetFps { get; set; } = 60;
    public bool IdleShowTitle { get; set; } = true;
    public bool IdleShowProgress { get; set; } = true;
    public int AutoHidePausedSec { get; set; } = 0;

    // Hover, Position & Game Mode
    public string SnapPosition { get; set; } = "top-center";
    public int CustomX { get; set; } = -1;
    public int CustomY { get; set; } = -1;
    public int MonitorIndex { get; set; } = 0;
    public int HoverOpenDelayMs { get; set; } = 60;
    public int HoverCloseDelayMs { get; set; } = 280;
    public bool TopMost { get; set; } = true;
    public bool ClickThroughGameMode { get; set; } = false;
    public bool ShowRemainingTime { get; set; } = false;
    public bool WheelVolumeControl { get; set; } = true;
    public bool PinExpanded { get; set; } = false;
    public bool CloseSettingsOnOutsideClick { get; set; } = true;
    public bool HubMinimizeOnOutsideClick { get; set; } = true;
    public bool HubHideOnOutsideClick { get; set; } = false;
    public string HubMiniDockPosition { get; set; } = "below"; // below | left | right
    public bool HubTopMost { get; set; } = true;
    public bool HubAdBlock { get; set; } = true;
    public Dictionary<string, string> HubLastUrls { get; set; } = new();
    public string HubLastUrl { get; set; } = "";
    public string HubLastPlatform { get; set; } = "ytmusic";

    // Lyrics / Subtitles
    public bool LyricsEnabled { get; set; } = true;
    public string LyricsPosition { get; set; } = "attached"; // attached | bottom-screen
    public string LyricsAnimation { get; set; } = "slide-blur"; // slide-blur | karaoke | glow-fade | typewriter
    public int LyricsLines { get; set; } = 2;
    public int LyricsFontSize { get; set; } = 15;
    public int LyricsMaxWidth { get; set; } = 520;
    public double LyricsOffsetSec { get; set; } = 0.0;
    public string LyricsNoTextBehavior { get; set; } = "hide"; // hide | instrumental
    public bool LyricsClickThrough { get; set; } = true;

    // 5-Band Web Audio Equalizer (60, 230, 910, 3600, 14000 Hz)
    public bool EqEnabled { get; set; } = false;
    public string EqPreset { get; set; } = "flat";
    public double[] EqGains { get; set; } = new[] { 0.0, 0.0, 0.0, 0.0, 0.0 };
    public double EqPreampDb { get; set; } = 0.0;

    // Jam & Local Bridge & FRP
    public int BridgePort { get; set; } = 38451;
    public string JamNickname { get; set; } = Environment.UserName;
    public string JamRemoteUrl { get; set; } = "";
    public string FrpExePath { get; set; } = "";
    public string FrpConfigPath { get; set; } = "";
    public int FrpRemotePort { get; set; } = 38451;
    public string FrpPublicHost { get; set; } = "";

    // Rebindable Global Hotkeys
    public Dictionary<string, string> Hotkeys { get; set; } = new()
    {
        ["toggleVisible"] = "Ctrl+Alt+O",
        ["toggleGameMode"] = "Ctrl+Alt+G",
        ["toggleLyrics"] = "Ctrl+Alt+L",
        ["togglePin"] = "Ctrl+Alt+P",
        ["playPause"] = "Ctrl+Alt+Space",
        ["nextTrack"] = "Ctrl+Alt+Right",
        ["prevTrack"] = "Ctrl+Alt+Left",
        ["shazam"] = "Ctrl+Alt+S",
        ["volUp"] = "Ctrl+Alt+Up",
        ["volDown"] = "Ctrl+Alt+Down"
    };

    // System
    public bool AutoStart { get; set; } = false;
    public bool Visible { get; set; } = true;
    public string Language { get; set; } = DetectDefaultLanguage();

    public static string DetectDefaultLanguage() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase)
            ? "ru"
            : "en";
}

public sealed class SettingsService
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRunName = "PulseOverlay";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();

    public string SettingsDir { get; }
    public string SettingsPath { get; }
    public OverlaySettings Current { get; private set; }

    public event Action<OverlaySettings>? SettingsChanged;

    public SettingsService()
    {
        SettingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PulseOverlay");
        Directory.CreateDirectory(SettingsDir);
        SettingsPath = Path.Combine(SettingsDir, "settings.json");
        Current = Load();
    }

    public OverlaySettings GetSnapshot()
    {
        lock (_sync)
        {
            return CloneSettings(Current);
        }
    }

    private static OverlaySettings CloneSettings(OverlaySettings src)
    {
        string json = JsonSerializer.Serialize(src, JsonOptions);
        var copy = JsonSerializer.Deserialize<OverlaySettings>(json, JsonOptions) ?? new OverlaySettings();
        Sanitize(copy);
        return copy;
    }

    public OverlaySettings Load()
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    string json = File.ReadAllText(SettingsPath);
                    var parsed = JsonSerializer.Deserialize<OverlaySettings>(json, JsonOptions);
                    if (parsed != null)
                    {
                        Sanitize(parsed);
                        return parsed;
                    }
                }
            }
            catch { }

            var fresh = new OverlaySettings();
            Sanitize(fresh);
            return fresh;
        }
    }

    public void Update(OverlaySettings updated, bool notify = true)
    {
        OverlaySettings snap;
        lock (_sync)
        {
            Sanitize(updated);
            Current = updated;
            SaveLocked();
            ApplyAutoStart(Current.AutoStart);
            snap = CloneSettings(Current);
        }
        if (notify) SettingsChanged?.Invoke(snap);
    }

    public void Patch(Action<OverlaySettings> mutator, bool notify = true)
    {
        OverlaySettings snap;
        lock (_sync)
        {
            mutator(Current);
            Sanitize(Current);
            SaveLocked();
            ApplyAutoStart(Current.AutoStart);
            snap = CloneSettings(Current);
        }
        if (notify) SettingsChanged?.Invoke(snap);
    }

    public void RecordHubUrl(string? platform, string url, bool forceSave)
    {
        lock (_sync)
        {
            Current.HubLastUrl = url;
            if (!string.IsNullOrEmpty(platform))
            {
                Current.HubLastUrls ??= new Dictionary<string, string>();
                Current.HubLastUrls[platform] = url;
                Current.HubLastPlatform = platform;
            }
            if (forceSave) SaveLocked();
        }
    }

    public OverlaySettings ResetToDefaults()
    {
        var fresh = new OverlaySettings();
        Update(fresh);
        return fresh;
    }

    public void Save()
    {
        lock (_sync)
        {
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Current, JsonOptions));
        }
        catch { }
    }

    public OverlaySettings? DeserializePatch(string json)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<OverlaySettings>(json, JsonOptions);
            if (parsed != null) Sanitize(parsed);
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private static void Sanitize(OverlaySettings s)
    {
        s.PreferredSource = string.IsNullOrWhiteSpace(s.PreferredSource) ? "auto" : s.PreferredSource.Trim();
        s.VolumeScope = s.VolumeScope == "master" ? "master" : "player";
        s.IdleOpacity = Math.Clamp(s.IdleOpacity, 0.2, 1.0);
        s.HoverOpacity = Math.Clamp(s.HoverOpacity, 0.3, 1.0);
        s.BlurStrength = Math.Clamp(s.BlurStrength, 0, 40);
        s.CornerRadius = Math.Clamp(s.CornerRadius, 6, 36);
        s.Scale = Math.Clamp(s.Scale, 0.75, 1.5);
        s.VisualizerSensitivity = Math.Clamp(s.VisualizerSensitivity, 0.3, 3.0);
        s.TargetFps = s.TargetFps is 30 or 60 or 120 ? s.TargetFps : 60;
        s.HoverOpenDelayMs = Math.Clamp(s.HoverOpenDelayMs, 0, 600);
        s.HoverCloseDelayMs = Math.Clamp(s.HoverCloseDelayMs, 50, 1000);
        s.LyricsLines = Math.Clamp(s.LyricsLines, 1, 3);
        s.LyricsFontSize = Math.Clamp(s.LyricsFontSize, 11, 28);
        s.LyricsMaxWidth = Math.Clamp(s.LyricsMaxWidth, 280, 1000);
        s.LyricsOffsetSec = Math.Clamp(Math.Round(s.LyricsOffsetSec, 2), -60.0, 60.0);
        s.BridgePort = s.BridgePort is >= 1024 and <= 65535 ? s.BridgePort : 38451;
        s.FrpRemotePort = s.FrpRemotePort is >= 1 and <= 65535 ? s.FrpRemotePort : 38451;
        if (s.HubMiniDockPosition is not ("below" or "left" or "right")) s.HubMiniDockPosition = "below";
        s.HubLastUrls ??= new Dictionary<string, string>();
        s.IgnoredSources ??= new List<string>();

        if (s.EqGains == null || s.EqGains.Length != 5)
            s.EqGains = new[] { 0.0, 0.0, 0.0, 0.0, 0.0 };
        for (int i = 0; i < 5; i++)
            s.EqGains[i] = Math.Clamp(Math.Round(s.EqGains[i], 1), -12.0, 12.0);
        s.EqPreampDb = Math.Clamp(Math.Round(s.EqPreampDb, 1), -12.0, 12.0);

        s.Hotkeys ??= new Dictionary<string, string>();
        var defaults = new OverlaySettings().Hotkeys;
        foreach (var kv in defaults)
        {
            if (!s.Hotkeys.ContainsKey(kv.Key))
                s.Hotkeys[kv.Key] = kv.Value;
        }
        foreach (string hkKey in new List<string>(s.Hotkeys.Keys))
            s.Hotkeys[hkKey] = NativeInterop.NormalizeHotkeyCombo(s.Hotkeys[hkKey]);

        if (string.IsNullOrWhiteSpace(s.JamNickname)) s.JamNickname = Environment.UserName;
        if (string.IsNullOrWhiteSpace(s.AccentColor)) s.AccentColor = "#7c5cff";
        s.Language = AppStrings.IsEnglish(s.Language) ? "en" : "ru";
    }

    private static void ApplyAutoStart(bool enable)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (key == null) return;
            if (enable)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                    key.SetValue(AppRunName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(AppRunName, throwOnMissingValue: false);
            }
        }
        catch { }
    }
}
