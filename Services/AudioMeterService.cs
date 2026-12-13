using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace PulseOverlay.Services;

/// <summary>
/// Captures real-time Windows default audio endpoint:
/// 1) WASAPI peak & master volume (IAudioMeterInformation / IAudioEndpointVolume)
/// 2) WASAPI Loopback PCM stream -> 20-band real FFT spectrum + 6s audio ring buffer for Shazam!
/// Zero external NuGet packages.
/// </summary>
public sealed class AudioMeterService : IDisposable
{
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const int FFT_SIZE = 512;
    private const int BAND_COUNT = 20;

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int NotImpl1();
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig]
        int GetPeakValue(out float pfPeak);
        [PreserveSig]
        int GetMeteringChannelCount(out int pnChannels);
        [PreserveSig]
        int GetChannelsPeakValues(int u32ChannelCount, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] afPeakValues);
    }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int ShareMode, int StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);
        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);
        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig]
        int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig]
        int Start();
        [PreserveSig]
        int Stop();
        [PreserveSig]
        int Reset();
        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);
        [PreserveSig]
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig]
        int ReleaseBuffer(uint NumFramesRead);
        [PreserveSig]
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        int NotImpl1();
        int NotImpl2();
        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
        [PreserveSig]
        int RegisterSessionNotification(IAudioSessionNotification SessionNotification);
        [PreserveSig]
        int UnregisterSessionNotification(IAudioSessionNotification SessionNotification);
    }

    [Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionNotification
    {
        [PreserveSig]
        int OnSessionCreated(IAudioSessionControl NewSession);
    }

    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int sessionCount);
        [PreserveSig]
        int GetSession(int sessionIndex, out IAudioSessionControl session);
    }

    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig]
        int GetState(out int pRetVal);
        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        [PreserveSig]
        int GetGroupingParam(out Guid pRetVal);
        [PreserveSig]
        int SetGroupingParam(ref Guid Override, ref Guid EventContext);
        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr NewNotifications);
        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr NewNotifications);
    }

    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig]
        int GetState(out int pRetVal);
        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        [PreserveSig]
        int GetGroupingParam(out Guid pRetVal);
        [PreserveSig]
        int SetGroupingParam(ref Guid Override, ref Guid EventContext);
        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr NewNotifications);
        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr NewNotifications);
        [PreserveSig]
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig]
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig]
        int GetProcessId(out uint pRetVal);
        [PreserveSig]
        int IsSystemSoundsSession();
        [PreserveSig]
        int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig]
        int SetMasterVolume(float fLevel, ref Guid eventContext);
        [PreserveSig]
        int GetMasterVolume(out float pfLevel);
        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);
        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    private IAudioMeterInformation? _meter;
    private IAudioEndpointVolume? _volume;
    private readonly float[] _channels = new float[2];
    private float _smoothed;
    private float _slowAvg = 0.05f;
    private DateTime _lastInitAttempt = DateTime.MinValue;

    // Loopback FFT + Shazam capture buffer
    private readonly object _fftLock = new();
    private readonly float[] _fftInput = new float[FFT_SIZE];
    private int _fftWritePos;
    private readonly float[] _bands = new float[BAND_COUNT];
    private readonly float[] _hann = new float[FFT_SIZE];
    private readonly Complex[] _fftWork = new Complex[FFT_SIZE];

    private readonly object _recLock = new();
    private float[] _ringMono = new float[48000 * 6];
    private int _ringWritePos;
    private int _ringCount;
    private int _sampleRate = 48000;

    private Thread? _loopbackThread;
    private volatile bool _disposed;

    // Session branding & ownership tracking so WebView2 audio appears cleanly as "PulseOverlay"
    // in Windows Volume Mixer and overlay volume never jumps between processes or unrelated WebView2 apps.
    private static readonly Guid PulseGroupingGuid = new("6B41E72A-8C35-4D91-A7F2-910C4E5D2B18");
    private static readonly Guid PulseLoopbackSessionGuid = new("B2E90844-1F2E-4A89-9D1C-5E7840219A03");
    private static readonly string PulseLoopbackSessionGuidToken = PulseLoopbackSessionGuid.ToString("B").ToLowerInvariant();
    private const string AppDisplayName = "PulseOverlay";
    private readonly string _appIconPath = ResolveAppIconPath();

    private readonly object _ownershipLock = new();
    private readonly Dictionary<string, HashSet<int>> _webviewPidsByTag = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<int> _ownedWebViewPids = new();
    private readonly Dictionary<int, (bool Owned, long CheckedTick)> _ancestorCache = new();
    private readonly HashSet<string> _seenOwnedInstances = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _sessionNotifyLock = new();
    private IAudioSessionManager2? _sessionNotifyMgr;
    private SessionCreatedSink? _sessionNotifySink;
    private int _brandScheduled;
    private DateTime _lastBrandSweepUtc = DateTime.MinValue;

    private readonly object _hubStateLock = new();
    private int _hubCachedPercent = 100;
    private bool _hubCachedMuted;
    private bool _hasHubCachedVolume;
    private volatile bool _embeddedHubOpen;

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class SessionCreatedSink : IAudioSessionNotification
    {
        private readonly AudioMeterService _owner;
        public SessionCreatedSink(AudioMeterService owner) => _owner = owner;

        public int OnSessionCreated(IAudioSessionControl newSession)
        {
            _owner.ScheduleOwnedBranding();
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public AudioMeterService()
    {
        for (int i = 0; i < FFT_SIZE; i++)
            _hann[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (FFT_SIZE - 1)));

        TryInit();
        StartLoopbackThread();
    }

    private void TryInit()
    {
        _lastInitAttempt = DateTime.UtcNow;
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out var device) == 0 && device != null)
            {
                Guid meterIid = typeof(IAudioMeterInformation).GUID;
                if (device.Activate(ref meterIid, 23, IntPtr.Zero, out var meterObj) == 0)
                    _meter = meterObj as IAudioMeterInformation;

                Guid volIid = typeof(IAudioEndpointVolume).GUID;
                if (device.Activate(ref volIid, 23, IntPtr.Zero, out var volObj) == 0)
                    _volume = volObj as IAudioEndpointVolume;
            }
        }
        catch
        {
            _meter = null;
            _volume = null;
        }
    }

    private void StartLoopbackThread()
    {
        _loopbackThread = new Thread(LoopbackWorker)
        {
            IsBackground = true,
            Name = "PulseWasapiLoopback"
        };
        _loopbackThread.SetApartmentState(ApartmentState.MTA);
        _loopbackThread.Start();
    }

    private void LoopbackWorker()
    {
        while (!_disposed)
        {
            IAudioClient? client = null;
            IAudioCaptureClient? capture = null;
            IntPtr formatPtr = IntPtr.Zero;
            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                if (enumerator.GetDefaultAudioEndpoint(0, 1, out var device) != 0 || device == null)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                Guid audioClientIid = typeof(IAudioClient).GUID;
                if (device.Activate(ref audioClientIid, 23, IntPtr.Zero, out var acObj) != 0 || acObj is not IAudioClient ac)
                {
                    Thread.Sleep(1500);
                    continue;
                }
                client = ac;

                if (client.GetMixFormat(out formatPtr) != 0 || formatPtr == IntPtr.Zero)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                var wfx = Marshal.PtrToStructure<WAVEFORMATEX>(formatPtr);
                bool isFloat = wfx.wFormatTag == 3 || (wfx.wFormatTag == 0xFFFE && wfx.wBitsPerSample == 32);
                int channels = Math.Max(1, (int)wfx.nChannels);
                int bits = wfx.wBitsPerSample;
                int blockAlign = Math.Max(1, (int)wfx.nBlockAlign);
                int sr = (int)Math.Max(8000, wfx.nSamplesPerSec);

                lock (_recLock)
                {
                    if (_sampleRate != sr)
                    {
                        _sampleRate = sr;
                        _ringMono = new float[sr * 6];
                        _ringWritePos = 0;
                        _ringCount = 0;
                    }
                }

                long hnsDuration = 1_000_000; // 100ms
                var loopbackGuidHandle = GCHandle.Alloc(PulseLoopbackSessionGuid, GCHandleType.Pinned);
                int initHr;
                try
                {
                    initHr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK, hnsDuration, 0, formatPtr, loopbackGuidHandle.AddrOfPinnedObject());
                }
                finally
                {
                    loopbackGuidHandle.Free();
                }
                if (initHr != 0)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                try
                {
                    Guid sessCtrlIid = typeof(IAudioSessionControl).GUID;
                    if (client.GetService(ref sessCtrlIid, out var scObj) == 0 && scObj is IAudioSessionControl sc)
                        TryApplyBranding(sc);
                }
                catch { }
                AttachSessionNotifications(device);
                ScheduleOwnedBranding();

                Guid captureIid = typeof(IAudioCaptureClient).GUID;
                if (client.GetService(ref captureIid, out var capObj) != 0 || capObj is not IAudioCaptureClient cap)
                {
                    Thread.Sleep(1500);
                    continue;
                }
                capture = cap;

                if (client.Start() != 0)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                while (!_disposed)
                {
                    Thread.Sleep(12);
                    if (capture.GetNextPacketSize(out uint packetFrames) != 0) break;

                    while (packetFrames > 0 && !_disposed)
                    {
                        if (capture.GetBuffer(out IntPtr dataPtr, out uint frames, out uint flags, out _, out _) != 0)
                        {
                            packetFrames = 0;
                            break;
                        }

                        try
                        {
                            bool silent = (flags & 0x2) != 0 || dataPtr == IntPtr.Zero;
                            ProcessCapturedFrames(dataPtr, (int)frames, channels, bits, blockAlign, isFloat, silent);
                        }
                        finally
                        {
                            capture.ReleaseBuffer(frames);
                        }

                        if (capture.GetNextPacketSize(out packetFrames) != 0) break;
                    }
                }
            }
            catch
            {
                Thread.Sleep(1200);
            }
            finally
            {
                try { client?.Stop(); } catch { }
                if (formatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPtr);
            }
        }
    }

    private void ProcessCapturedFrames(IntPtr dataPtr, int frames, int channels, int bits, int blockAlign, bool isFloat, bool silent)
    {
        if (frames <= 0) return;

        int byteCount = frames * blockAlign;
        byte[] raw = silent ? Array.Empty<byte>() : new byte[byteCount];
        if (!silent) Marshal.Copy(dataPtr, raw, 0, byteCount);

        lock (_fftLock)
        lock (_recLock)
        {
            for (int f = 0; f < frames; f++)
            {
                float mono = 0f;
                if (!silent)
                {
                    int frameOffset = f * blockAlign;
                    if (isFloat && bits == 32)
                    {
                        for (int ch = 0; ch < channels; ch++)
                            mono += BitConverter.ToSingle(raw, frameOffset + ch * 4);
                        mono /= channels;
                    }
                    else if (bits == 16)
                    {
                        for (int ch = 0; ch < channels; ch++)
                            mono += BitConverter.ToInt16(raw, frameOffset + ch * 2) / 32768f;
                        mono /= channels;
                    }
                }

                _fftInput[_fftWritePos] = mono;
                _fftWritePos = (_fftWritePos + 1) % FFT_SIZE;

                _ringMono[_ringWritePos] = mono;
                _ringWritePos = (_ringWritePos + 1) % _ringMono.Length;
                if (_ringCount < _ringMono.Length) _ringCount++;
            }
        }
    }

    private IAudioMeterInformation[] _cachedPlayerMeters = Array.Empty<IAudioMeterInformation>();
    private IAudioMeterInformation[] _cachedIgnoredMeters = Array.Empty<IAudioMeterInformation>();
    private DateTime _lastSessionMeterRefresh = DateTime.MinValue;
    private string _cachedMeterKey = "";
    private int _refreshRunning;

    public (float Peak, float Left, float Right, float Beat, float[] Bands) Sample(
        double sensitivity,
        bool isPlaying = true,
        string? sourceId = null,
        string? platform = null,
        System.Collections.Generic.IReadOnlyList<string>? ignored = null)
    {
        if (!isPlaying)
        {
            _smoothed *= 0.65f;
            _slowAvg = 0.05f;
            float[] restBands = new float[BAND_COUNT];
            for (int b = 0; b < BAND_COUNT; b++)
            {
                _bands[b] *= 0.65f;
                restBands[b] = _bands[b];
            }
            return (_smoothed, _smoothed, _smoothed, 0f, restBands);
        }

        if (_meter == null && (DateTime.UtcNow - _lastInitAttempt).TotalSeconds > 5)
            TryInit();

        float raw = 0f;
        float left = 0f;
        float right = 0f;

        if (_meter != null)
        {
            try
            {
                if (_meter.GetPeakValue(out float p) == 0)
                    raw = p;
                if (_meter.GetMeteringChannelCount(out int count) == 0 && count >= 2)
                {
                    if (_meter.GetChannelsPeakValues(2, _channels) == 0)
                    {
                        left = _channels[0];
                        right = _channels[1];
                    }
                }
                else
                {
                    left = raw;
                    right = raw;
                }
            }
            catch
            {
                _meter = null;
            }
        }

        // Isolate visualizer energy strictly to the active music player's WASAPI sessions
        float bandScale = 1f;
        var (hasPlayerSessions, playerPeak, ignoredPeak) = SampleSessionMeters(sourceId, platform, ignored);
        if (hasPlayerSessions)
        {
            raw = playerPeak;
            float lrScale = raw > 0.0005f ? Math.Clamp(playerPeak / Math.Max(0.0005f, Math.Max(left, right)), 0f, 1.5f) : 0f;
            left = Math.Clamp(left * lrScale, 0f, 1f);
            right = Math.Clamp(right * lrScale, 0f, 1f);

            if (playerPeak < 0.002f)
                bandScale = 0f;
            else if (ignoredPeak > 0.004f)
                bandScale = Math.Clamp(playerPeak / Math.Max(playerPeak + ignoredPeak * 0.85f, 1e-4f), 0.12f, 1f);
        }
        else if (ignoredPeak > 0.004f)
        {
            raw = Math.Max(0f, raw - ignoredPeak);
            left = Math.Max(0f, left - ignoredPeak);
            right = Math.Max(0f, right - ignoredPeak);
            bandScale = raw < 0.003f ? 0f : Math.Clamp(raw / Math.Max(raw + ignoredPeak, 1e-4f), 0.1f, 1f);
        }

        float scaled = Math.Clamp(raw * (float)sensitivity, 0f, 1f);
        _smoothed = _smoothed * 0.62f + scaled * 0.38f;
        _slowAvg = _slowAvg * 0.96f + scaled * 0.04f;
        float beat = scaled < 0.005f ? 0f : Math.Clamp((scaled - _slowAvg) * 3.2f, 0f, 1f);

        float[] bandCopy = new float[BAND_COUNT];
        ComputeFftBands((float)sensitivity, bandScale, bandCopy);

        return (
            _smoothed,
            Math.Clamp(left * (float)sensitivity, 0f, 1f),
            Math.Clamp(right * (float)sensitivity, 0f, 1f),
            beat,
            bandCopy
        );
    }

    private (bool HasPlayerSessions, float PlayerPeak, float IgnoredPeak) SampleSessionMeters(
        string? sourceId,
        string? platform,
        System.Collections.Generic.IReadOnlyList<string>? ignored)
    {
        string igKey = ignored != null ? string.Join(",", ignored) : "";
        string key = $"{sourceId}|{platform}|{igKey}";
        if (key != _cachedMeterKey || (DateTime.UtcNow - _lastSessionMeterRefresh).TotalMilliseconds >= 450)
        {
            if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) == 0)
            {
                _cachedMeterKey = key;
                _lastSessionMeterRefresh = DateTime.UtcNow;
                var igCopy = ignored != null ? ignored.ToArray() : null;
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try { RefreshSessionMeters(sourceId, platform, igCopy); }
                    catch { }
                    finally { Interlocked.Exchange(ref _refreshRunning, 0); }
                });
            }
        }

        var playerMeters = _cachedPlayerMeters;
        var ignoredMeters = _cachedIgnoredMeters;
        float playerPeak = 0f;
        float ignoredPeak = 0f;
        bool hasPlayer = playerMeters.Length > 0;

        for (int i = 0; i < playerMeters.Length; i++)
        {
            try
            {
                if (playerMeters[i].GetPeakValue(out float p) == 0 && p > playerPeak)
                    playerPeak = p;
            }
            catch { }
        }
        for (int i = 0; i < ignoredMeters.Length; i++)
        {
            try
            {
                if (ignoredMeters[i].GetPeakValue(out float p) == 0 && p > ignoredPeak)
                    ignoredPeak = p;
            }
            catch { }
        }
        return (hasPlayer, playerPeak, ignoredPeak);
    }

    private void RefreshSessionMeters(
        string? sourceId,
        string? platform,
        IReadOnlyList<string>? ignored)
    {
        var nextPlayer = new List<IAudioMeterInformation>();
        var nextIgnored = new List<IAudioMeterInformation>();

        bool explicitHub = IsEmbeddedHubExplicitTarget(sourceId);
        bool openHubFallback = IsEmbeddedHubTarget(sourceId, platform, allowOpenHubFallback: true);
        var targets = ResolveTargetProcessHints(sourceId, platform);
        ForEachAudioSession((pid, procName, ctrl2) =>
        {
            if (ctrl2 is not IAudioMeterInformation meter) return;
            if (pid == (uint)Environment.ProcessId || IsLoopbackSession(ctrl2)) return;

            if (IsSessionMatchingTarget(pid, procName, explicitHub, openHubFallback, targets, ignored, out _))
                nextPlayer.Add(meter);
            else if (procName is not "idle" and not "audiodg")
                nextIgnored.Add(meter);
        });

        _cachedPlayerMeters = nextPlayer.ToArray();
        _cachedIgnoredMeters = nextIgnored.ToArray();
    }

    private void ComputeFftBands(float sensitivity, float bandScale, float[] outBands)
    {
        if (bandScale <= 0.001f)
        {
            for (int b = 0; b < BAND_COUNT; b++)
            {
                _bands[b] *= 0.65f;
                outBands[b] = _bands[b];
            }
            return;
        }

        lock (_fftLock)
        {
            int pos = _fftWritePos;
            for (int i = 0; i < FFT_SIZE; i++)
            {
                float s = _fftInput[(pos + i) % FFT_SIZE] * _hann[i];
                _fftWork[i] = new Complex(s, 0);
            }
        }

        FftInPlace(_fftWork);

        // Map FFT bins [1 .. FFT_SIZE/2] logarithmically into BAND_COUNT bands
        int half = FFT_SIZE / 2;
        for (int b = 0; b < BAND_COUNT; b++)
        {
            double t0 = (double)b / BAND_COUNT;
            double t1 = (double)(b + 1) / BAND_COUNT;
            int bin0 = Math.Clamp((int)Math.Floor(Math.Pow(half, t0)), 1, half - 1);
            int bin1 = Math.Clamp((int)Math.Ceiling(Math.Pow(half, t1)), bin0 + 1, half);

            double sum = 0;
            for (int k = bin0; k < bin1; k++)
                sum += _fftWork[k].Magnitude;

            float mag = (float)(sum / Math.Max(1, bin1 - bin0));
            // Perceptual scaling + mild high-frequency tilt
            float val = Math.Clamp(MathF.Sqrt(mag * 0.28f) * sensitivity * bandScale * (0.85f + b * 0.03f), 0f, 1f);
            _bands[b] = val > _bands[b]
                ? _bands[b] * 0.35f + val * 0.65f
                : _bands[b] * 0.72f + val * 0.28f;
            outBands[b] = _bands[b];
        }
    }

    private static void FftInPlace(Complex[] buffer)
    {
        int n = buffer.Length;
        int bits = 0;
        while ((1 << bits) < n) bits++;

        for (int i = 0; i < n; i++)
        {
            int rev = 0;
            for (int j = 0; j < bits; j++)
                if ((i & (1 << j)) != 0) rev |= 1 << (bits - 1 - j);
            if (rev > i)
                (buffer[i], buffer[rev]) = (buffer[rev], buffer[i]);
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            var wlen = new Complex(Math.Cos(ang), Math.Sin(ang));
            for (int i = 0; i < n; i += len)
            {
                var w = Complex.One;
                for (int j = 0; j < len / 2; j++)
                {
                    var u = buffer[i + j];
                    var v = buffer[i + j + len / 2] * w;
                    buffer[i + j] = u + v;
                    buffer[i + j + len / 2] = u - v;
                    w *= wlen;
                }
            }
        }
    }

    /// <summary>
    /// Exports recent WASAPI loopback mono PCM audio (16-bit WAV) for Shazam recognition.
    /// </summary>
    public bool ExportRecentWav(string outPath, int maxSeconds = 5)
    {
        float[] samples;
        int sr;
        lock (_recLock)
        {
            if (_ringCount < 8000) return false;
            sr = _sampleRate;
            int take = Math.Min(_ringCount, sr * maxSeconds);
            samples = new float[take];
            int start = (_ringWritePos - take + _ringMono.Length) % _ringMono.Length;
            for (int i = 0; i < take; i++)
                samples[i] = _ringMono[(start + i) % _ringMono.Length];
        }

        // Verify audio isn't pure silence
        double energy = 0;
        for (int i = 0; i < samples.Length; i += 8)
            energy += Math.Abs(samples[i]);
        if (energy / Math.Max(1, samples.Length / 8) < 0.0004)
            return false;

        using var fs = File.Create(outPath);
        using var bw = new BinaryWriter(fs);
        int dataBytes = samples.Length * 2;
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sr);
        bw.Write(sr * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        for (int i = 0; i < samples.Length; i++)
        {
            short pcm = (short)Math.Clamp((int)(samples[i] * 32767f), -32768, 32767);
            bw.Write(pcm);
        }
        return true;
    }

    public void MarkEmbeddedHubOpen(bool isOpen)
    {
        _embeddedHubOpen = isOpen;
    }

    public void UpdateOwnedWebViewProcesses(string sourceTag, IEnumerable<int> processIds)
    {
        if (string.IsNullOrWhiteSpace(sourceTag) || processIds == null) return;
        lock (_ownershipLock)
        {
            var set = new HashSet<int>();
            foreach (int pid in processIds)
            {
                if (pid > 0 && pid != Environment.ProcessId)
                {
                    set.Add(pid);
                    _ancestorCache[pid] = (true, Environment.TickCount64);
                }
            }
            _webviewPidsByTag[sourceTag] = set;

            var merged = new HashSet<int>();
            foreach (var kv in _webviewPidsByTag)
            {
                foreach (int pid in kv.Value)
                    merged.Add(pid);
            }
            _ownedWebViewPids = merged;
        }
        ScheduleOwnedBranding();
    }

    public void BrandOwnedAudioSessions()
    {
        lock (_brandLock)
        {
            _lastBrandSweepUtc = DateTime.UtcNow;
            ForEachAudioSession((_, _, _) => { });
        }
    }

    private readonly object _brandLock = new();

    private void ScheduleOwnedBranding()
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _brandScheduled, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                Thread.Sleep(35);
                if (!_disposed) BrandOwnedAudioSessions();
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _brandScheduled, 0);
            }
        });
    }

    private void AttachSessionNotifications(IMMDevice device)
    {
        lock (_sessionNotifyLock)
        {
            try
            {
                if (_sessionNotifyMgr != null && _sessionNotifySink != null)
                {
                    try { _sessionNotifyMgr.UnregisterSessionNotification(_sessionNotifySink); } catch { }
                }
                _sessionNotifyMgr = null;

                Guid mgrIid = typeof(IAudioSessionManager2).GUID;
                if (device.Activate(ref mgrIid, 23, IntPtr.Zero, out var mgrObj) == 0 && mgrObj is IAudioSessionManager2 mgr)
                {
                    _sessionNotifySink ??= new SessionCreatedSink(this);
                    if (mgr.RegisterSessionNotification(_sessionNotifySink) == 0)
                        _sessionNotifyMgr = mgr;
                }
            }
            catch { }
        }
    }

    private static string ResolveAppIconPath()
    {
        try
        {
            string? procPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(procPath) &&
                procPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(procPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(procPath))
            {
                return $"{procPath},0";
            }
            string candidate = Path.Combine(AppContext.BaseDirectory, "PulseOverlay.exe");
            if (File.Exists(candidate))
                return $"{candidate},0";
            string ico = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(ico))
                return ico;
        }
        catch { }
        return "";
    }

    private static bool IsLoopbackSession(IAudioSessionControl2 ctrl2)
    {
        try
        {
            if (ctrl2.GetSessionIdentifier(out string sid) == 0 && !string.IsNullOrEmpty(sid))
                return sid.IndexOf(PulseLoopbackSessionGuidToken, StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { }
        return false;
    }

    private bool IsOwnedWebViewProcess(int pid, string procName)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return false;
        lock (_ownershipLock)
        {
            if (_ownedWebViewPids.Contains(pid))
                return true;
        }

        if (!procName.Contains("webview", StringComparison.OrdinalIgnoreCase))
            return false;

        long nowTick = Environment.TickCount64;
        lock (_ownershipLock)
        {
            if (_ancestorCache.TryGetValue(pid, out var cached) && (nowTick - cached.CheckedTick) < 10_000)
                return cached.Owned;
        }

        bool owned = CheckProcessDescendantOfSelf(pid);
        lock (_ownershipLock)
        {
            if (_ancestorCache.Count > 256) _ancestorCache.Clear();
            _ancestorCache[pid] = (owned, nowTick);
            if (owned)
            {
                var copy = new HashSet<int>(_ownedWebViewPids) { pid };
                _ownedWebViewPids = copy;
            }
        }
        return owned;
    }

    private bool CheckProcessDescendantOfSelf(int targetPid)
    {
        const uint TH32CS_SNAPPROCESS = 0x00000002;
        IntPtr snap = IntPtr.Zero;
        try
        {
            snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1))
                return false;

            var parents = new Dictionary<int, int>(128);
            var pe = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref pe))
            {
                do
                {
                    parents[(int)pe.th32ProcessID] = (int)pe.th32ParentProcessID;
                }
                while (Process32NextW(snap, ref pe));
            }

            HashSet<int> knownOwned;
            lock (_ownershipLock)
                knownOwned = _ownedWebViewPids;

            int cur = targetPid;
            int selfPid = Environment.ProcessId;
            for (int depth = 0; depth < 6; depth++)
            {
                if (!parents.TryGetValue(cur, out int ppid) || ppid <= 0 || ppid == cur)
                    break;
                if (ppid == selfPid || knownOwned.Contains(ppid))
                    return true;
                cur = ppid;
            }
        }
        catch { }
        finally
        {
            if (snap != IntPtr.Zero && snap != new IntPtr(-1))
                CloseHandle(snap);
        }
        return false;
    }

    private void TryApplyBranding(IAudioSessionControl ctrl)
    {
        try
        {
            Guid ctx = Guid.Empty;
            if (ctrl.GetDisplayName(out string curName) != 0 || !string.Equals(curName, AppDisplayName, StringComparison.Ordinal))
                ctrl.SetDisplayName(AppDisplayName, ref ctx);

            if (!string.IsNullOrEmpty(_appIconPath) &&
                (ctrl.GetIconPath(out string curIcon) != 0 || !string.Equals(curIcon, _appIconPath, StringComparison.OrdinalIgnoreCase)))
            {
                ctrl.SetIconPath(_appIconPath, ref ctx);
            }

            if (ctrl.GetGroupingParam(out Guid curGroup) != 0 || curGroup != PulseGroupingGuid)
            {
                var grp = PulseGroupingGuid;
                ctrl.SetGroupingParam(ref grp, ref ctx);
            }
        }
        catch { }
    }

    private void TrySyncNewOwnedSessionVolume(IAudioSessionControl2 ctrl2)
    {
        try
        {
            if (ctrl2.GetSessionInstanceIdentifier(out string instId) != 0 || string.IsNullOrEmpty(instId))
                return;

            bool isNew;
            lock (_ownershipLock)
            {
                if (_seenOwnedInstances.Count > 128) _seenOwnedInstances.Clear();
                isNew = _seenOwnedInstances.Add(instId);
            }
            if (!isNew) return;

            int targetPct;
            bool targetMuted;
            lock (_hubStateLock)
            {
                if (!_hasHubCachedVolume) return;
                targetPct = _hubCachedPercent;
                targetMuted = _hubCachedMuted;
            }

            if (ctrl2 is ISimpleAudioVolume sav)
            {
                Guid ctx = Guid.Empty;
                sav.SetMasterVolume(Math.Clamp(targetPct / 100f, 0f, 1f), ref ctx);
                sav.SetMute(targetMuted, ref ctx);
            }
        }
        catch { }
    }

    public static bool IsEmbeddedHubExplicitTarget(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return false;
        string low = sourceId.ToLowerInvariant();
        return low.Contains("webview") || low.Contains("embedded") || low.Contains("pulseoverlay");
    }

    private bool IsEmbeddedHubTarget(string? sourceId, string? platform, bool allowOpenHubFallback)
    {
        if (IsEmbeddedHubExplicitTarget(sourceId)) return true;
        if (string.Equals(platform, "embedded", StringComparison.OrdinalIgnoreCase)) return true;
        if (allowOpenHubFallback && string.IsNullOrWhiteSpace(sourceId) && _embeddedHubOpen) return true;
        return false;
    }

    public static string FormatTargetLabel(string procName, bool isOwnedWebView, string? lang = null)
    {
        if (isOwnedWebView) return AppDisplayName;
        string low = (procName ?? "").Trim().ToLowerInvariant();
        if (low.StartsWith("pulseoverlay", StringComparison.Ordinal) || low.Contains("msedgewebview", StringComparison.Ordinal))
            return AppDisplayName;
        if (low.Contains("yandex", StringComparison.Ordinal)) return AppStrings.T(lang, "Яндекс Музыка", "Yandex Music");
        if (low == "spotify") return "Spotify";
        if (low == "firefox") return "Firefox";
        if (low == "chrome") return "Chrome";
        if (low == "msedge") return "Edge";
        if (low == "opera") return "Opera";
        if (low == "brave") return "Brave";
        if (low == "vivaldi") return "Vivaldi";
        if (low is "applemusic" or "itunes") return "Apple Music";
        if (low == "aimp") return "AIMP";
        if (low == "foobar2000") return "foobar2000";
        if (low == "vlc") return "VLC";
        return string.IsNullOrWhiteSpace(procName) ? AppStrings.T(lang, "Плеер", "Player") : procName;
    }

    public (int Percent, bool Muted, string TargetLabel) GetScopedVolume(
        string scope,
        string? sourceId,
        string? platform,
        System.Collections.Generic.IReadOnlyList<string>? ignored,
        string? lang = null)
    {
        if (scope != "master")
        {
            var sessions = FindTargetSessions(sourceId, platform, ignored, lang);
            if (sessions.Count > 0)
            {
                float sum = 0f;
                int count = 0;
                bool anyUnmuted = false;
                string label = sessions[0].Label;
                foreach (var (sav, _) in sessions)
                {
                    try
                    {
                        if (sav.GetMasterVolume(out float lvl) == 0)
                        {
                            sum += Math.Clamp(lvl, 0f, 1f);
                            count++;
                        }
                        if (sav.GetMute(out bool m) == 0 && !m)
                            anyUnmuted = true;
                    }
                    catch { }
                }
                if (count > 0)
                {
                    int pct = (int)Math.Round(sum / count * 100f);
                    bool muted = !anyUnmuted;
                    if (label == AppDisplayName || IsEmbeddedHubTarget(sourceId, platform, allowOpenHubFallback: true))
                    {
                        lock (_hubStateLock)
                        {
                            _hubCachedPercent = pct;
                            _hubCachedMuted = muted;
                            _hasHubCachedVolume = true;
                        }
                    }
                    return (pct, muted, label);
                }
            }

            if (IsEmbeddedHubTarget(sourceId, platform, allowOpenHubFallback: true))
            {
                lock (_hubStateLock)
                {
                    if (_hasHubCachedVolume || IsEmbeddedHubExplicitTarget(sourceId) || _embeddedHubOpen)
                        return (_hubCachedPercent, _hubCachedMuted, AppDisplayName);
                }
            }
        }
        var master = GetMasterVolume();
        return (master.Percent, master.Muted, AppStrings.T(lang, "Система", "System"));
    }

    public (int Percent, bool Muted, string TargetLabel) AdjustScopedVolume(
        int deltaPercent,
        string scope,
        string? sourceId,
        string? platform,
        System.Collections.Generic.IReadOnlyList<string>? ignored,
        string? lang = null)
    {
        if (scope != "master")
        {
            var sessions = FindTargetSessions(sourceId, platform, ignored, lang);
            if (sessions.Count > 0 || IsEmbeddedHubTarget(sourceId, platform, allowOpenHubFallback: true))
            {
                var cur = GetScopedVolume("player", sourceId, platform, ignored, lang);
                int nextPct = Math.Clamp(cur.Percent + deltaPercent, 0, 100);
                return SetScopedVolume(nextPct, "player", sourceId, platform, ignored, unmuteIfUp: deltaPercent > 0, lang: lang);
            }
            var passive = GetMasterVolume();
            return (passive.Percent, passive.Muted, AppStrings.T(lang, "Нет активного плеера", "No active player"));
        }
        var m = AdjustMasterVolume(deltaPercent);
        return (m.Percent, m.Muted, AppStrings.T(lang, "Система", "System"));
    }

    public (int Percent, bool Muted, string TargetLabel) SetScopedVolume(
        int percent,
        string scope,
        string? sourceId,
        string? platform,
        System.Collections.Generic.IReadOnlyList<string>? ignored,
        bool unmuteIfUp = true,
        string? lang = null)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        if (scope != "master")
        {
            var sessions = FindTargetSessions(sourceId, platform, ignored, lang);
            if (sessions.Count > 0)
            {
                float scalar = clamped / 100f;
                Guid ctx = Guid.Empty;
                foreach (var (sav, _) in sessions)
                {
                    try
                    {
                        sav.SetMasterVolume(scalar, ref ctx);
                        if (unmuteIfUp && clamped > 0) sav.SetMute(false, ref ctx);
                    }
                    catch { }
                }
                var updated = GetScopedVolume("player", sourceId, platform, ignored, lang);
                return updated;
            }

            if (IsEmbeddedHubTarget(sourceId, platform, allowOpenHubFallback: true))
            {
                lock (_hubStateLock)
                {
                    _hubCachedPercent = clamped;
                    if (unmuteIfUp && clamped > 0) _hubCachedMuted = false;
                    _hasHubCachedVolume = true;
                    return (_hubCachedPercent, _hubCachedMuted, AppDisplayName);
                }
            }

            var passive = GetMasterVolume();
            return (passive.Percent, passive.Muted, AppStrings.T(lang, "Нет активного плеера", "No active player"));
        }
        var m = SetMasterVolume(clamped);
        return (m.Percent, m.Muted, AppStrings.T(lang, "Система", "System"));
    }

    public (int Percent, bool Muted, string TargetLabel) ToggleScopedMute(
        string scope,
        string? sourceId,
        string? platform,
        System.Collections.Generic.IReadOnlyList<string>? ignored,
        string? lang = null)
    {
        if (scope != "master")
        {
            var sessions = FindTargetSessions(sourceId, platform, ignored, lang);
            if (sessions.Count > 0)
            {
                var cur = GetScopedVolume("player", sourceId, platform, ignored, lang);
                bool nextMute = !cur.Muted;
                Guid ctx = Guid.Empty;
                foreach (var (sav, _) in sessions)
                {
                    try { sav.SetMute(nextMute, ref ctx); } catch { }
                }
                return GetScopedVolume("player", sourceId, platform, ignored, lang);
            }

            if (IsEmbeddedHubTarget(sourceId, platform, allowOpenHubFallback: true))
            {
                lock (_hubStateLock)
                {
                    _hubCachedMuted = !_hubCachedMuted;
                    _hasHubCachedVolume = true;
                    return (_hubCachedPercent, _hubCachedMuted, AppDisplayName);
                }
            }

            var passive = GetMasterVolume();
            return (passive.Percent, passive.Muted, AppStrings.T(lang, "Нет активного плеера", "No active player"));
        }
        var m = ToggleMute();
        return (m.Percent, m.Muted, AppStrings.T(lang, "Система", "System"));
    }

    private void ForEachAudioSession(Action<uint, string, IAudioSessionControl2> visitor)
    {
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out var device) != 0 || device == null)
                return;

            Guid mgrIid = typeof(IAudioSessionManager2).GUID;
            if (device.Activate(ref mgrIid, 23, IntPtr.Zero, out var mgrObj) != 0 || mgrObj is not IAudioSessionManager2 mgr)
                return;

            if (mgr.GetSessionEnumerator(out var sessionEnum) != 0 || sessionEnum == null)
                return;

            if (sessionEnum.GetCount(out int count) != 0)
                return;

            var pidCache = new Dictionary<uint, string>();
            for (int i = 0; i < count; i++)
            {
                if (sessionEnum.GetSession(i, out var ctrl) != 0 || ctrl == null) continue;
                if (ctrl is not IAudioSessionControl2 ctrl2) continue;
                if (ctrl2.GetProcessId(out uint pid) != 0 || pid == 0) continue;

                if (!pidCache.TryGetValue(pid, out string? procName))
                {
                    procName = "";
                    try
                    {
                        using var p = Process.GetProcessById((int)pid);
                        procName = p.ProcessName.ToLowerInvariant();
                    }
                    catch { }
                    pidCache[pid] = procName;
                }

                if (string.IsNullOrEmpty(procName)) continue;

                bool isSelf = pid == (uint)Environment.ProcessId;
                bool isOwnedWv = !isSelf && IsOwnedWebViewProcess((int)pid, procName);
                if (isSelf || isOwnedWv)
                {
                    if (ctrl is IAudioSessionControl sessionCtrl)
                        TryApplyBranding(sessionCtrl);
                    if (isOwnedWv)
                        TrySyncNewOwnedSessionVolume(ctrl2);
                }

                visitor(pid, procName, ctrl2);
            }
        }
        catch { }
    }

    private static bool MatchesPlayerHint(string procName, List<string> targets)
    {
        foreach (string hint in targets)
        {
            if (procName == hint ||
                (hint == "yandex" && procName.Contains("yandex", StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    private bool IsSessionMatchingTarget(
        uint pid,
        string procName,
        bool explicitHub,
        bool openHubFallback,
        List<string> targets,
        IReadOnlyList<string>? ignored,
        out bool isOwnedWebView)
    {
        isOwnedWebView = IsOwnedWebViewProcess((int)pid, procName);
        if (explicitHub)
            return isOwnedWebView;

        if (procName.Contains("msedgewebview", StringComparison.Ordinal))
            return isOwnedWebView && (openHubFallback || targets.Contains("ownedwebview"));

        return !MediaBridgeService.IsAppIgnored(procName, ignored) && MatchesPlayerHint(procName, targets);
    }

    private List<(ISimpleAudioVolume Sav, string Label)> FindTargetSessions(
        string? sourceId,
        string? platform,
        IReadOnlyList<string>? ignored,
        string? lang = null)
    {
        var result = new List<(ISimpleAudioVolume, string)>();
        bool explicitHub = IsEmbeddedHubExplicitTarget(sourceId);
        bool openHubFallback = IsEmbeddedHubTarget(sourceId, platform, allowOpenHubFallback: true);
        var targets = ResolveTargetProcessHints(sourceId, platform);

        ForEachAudioSession((pid, procName, ctrl2) =>
        {
            if (ctrl2 is not ISimpleAudioVolume sav) return;

            // Never control or read PulseOverlay's own loopback capture session as playback audio
            if (pid == (uint)Environment.ProcessId || IsLoopbackSession(ctrl2))
                return;

            if (IsSessionMatchingTarget(pid, procName, explicitHub, openHubFallback, targets, ignored, out bool isOwnedWebView))
                result.Add((sav, FormatTargetLabel(procName, isOwnedWebView, lang)));
        });
        return result;
    }

    private static List<string> ResolveTargetProcessHints(string? sourceId, string? platform)
    {
        var hints = new List<string>();
        string lowSrc = (sourceId ?? "").ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(lowSrc))
        {
            if (lowSrc.Contains("webview") || lowSrc.Contains("embedded") || lowSrc.Contains("pulseoverlay"))
            {
                hints.Add("ownedwebview");
            }
            else if (lowSrc.Contains("firefox")) hints.Add("firefox");
            else if (lowSrc.Contains("chrome")) hints.Add("chrome");
            else if (lowSrc.Contains("msedge") || lowSrc.Contains("edge")) hints.Add("msedge");
            else if (lowSrc.Contains("opera")) hints.Add("opera");
            else if (lowSrc.Contains("brave")) hints.Add("brave");
            else if (lowSrc.Contains("vivaldi")) hints.Add("vivaldi");
            else if (lowSrc.Contains("yandex")) { hints.Add("yandexmusic"); hints.Add("yandex"); }
            else if (lowSrc.Contains("spotify")) hints.Add("spotify");
            else if (lowSrc.Contains("itunes") || lowSrc.Contains("apple")) { hints.Add("applemusic"); hints.Add("itunes"); }
            else
            {
                string raw = lowSrc.StartsWith("smtc:") ? lowSrc[5..] : lowSrc;
                string name = Path.GetFileNameWithoutExtension(raw);
                if (!string.IsNullOrWhiteSpace(name)) hints.Add(name);
            }
        }

        if (hints.Count == 0)
        {
            if (platform == "yandex") { hints.Add("yandexmusic"); hints.Add("yandex"); }
            else if (platform == "spotify") hints.Add("spotify");
            else if (platform == "embedded") hints.Add("ownedwebview");
            else
            {
                hints.Add("ownedwebview");
                hints.Add("yandexmusic");
                hints.Add("spotify");
                hints.Add("aimp");
                hints.Add("foobar2000");
                hints.Add("vlc");
                hints.Add("applemusic");
            }
        }
        return hints;
    }

    public (int Percent, bool Muted) GetMasterVolume()
    {
        if (_volume == null) return (100, false);
        try
        {
            _volume.GetMasterVolumeLevelScalar(out float scalar);
            _volume.GetMute(out bool muted);
            return ((int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100f), muted);
        }
        catch
        {
            _volume = null;
            return (100, false);
        }
    }

    public (int Percent, bool Muted) AdjustMasterVolume(int deltaPercent)
    {
        if (_volume == null) TryInit();
        if (_volume == null) return (100, false);
        try
        {
            _volume.GetMasterVolumeLevelScalar(out float scalar);
            float next = Math.Clamp(scalar + deltaPercent / 100f, 0f, 1f);
            Guid ctx = Guid.Empty;
            _volume.SetMasterVolumeLevelScalar(next, ref ctx);
            if (deltaPercent > 0)
                _volume.SetMute(false, ref ctx);
            _volume.GetMute(out bool muted);
            return ((int)Math.Round(next * 100f), muted);
        }
        catch
        {
            _volume = null;
            return (100, false);
        }
    }

    public (int Percent, bool Muted) SetMasterVolume(int percent)
    {
        if (_volume == null) TryInit();
        if (_volume == null) return (100, false);
        try
        {
            float next = Math.Clamp(percent / 100f, 0f, 1f);
            Guid ctx = Guid.Empty;
            _volume.SetMasterVolumeLevelScalar(next, ref ctx);
            if (percent > 0) _volume.SetMute(false, ref ctx);
            _volume.GetMute(out bool muted);
            return ((int)Math.Round(next * 100f), muted);
        }
        catch
        {
            _volume = null;
            return (100, false);
        }
    }

    public (int Percent, bool Muted) ToggleMute()
    {
        if (_volume == null) TryInit();
        if (_volume == null) return (100, false);
        try
        {
            _volume.GetMute(out bool muted);
            Guid ctx = Guid.Empty;
            _volume.SetMute(!muted, ref ctx);
            _volume.GetMasterVolumeLevelScalar(out float scalar);
            return ((int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100f), !muted);
        }
        catch
        {
            _volume = null;
            return (100, false);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_sessionNotifyLock)
        {
            try
            {
                if (_sessionNotifyMgr != null && _sessionNotifySink != null)
                    _sessionNotifyMgr.UnregisterSessionNotification(_sessionNotifySink);
            }
            catch { }
            _sessionNotifyMgr = null;
            _sessionNotifySink = null;
        }
        _meter = null;
        _volume = null;
    }
}
