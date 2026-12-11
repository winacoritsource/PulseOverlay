using System;
using System.Threading;
using System.Windows.Forms;
using PulseOverlay.Services;

namespace PulseOverlay;

internal static class Program
{
    private const string MutexName = "PulseOverlay_SingleInstance_Mutex";
    private const string WakeEventName = "PulseOverlay_ShowSignal_Event";

    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, MutexName, out bool isNew);
        if (!isNew)
        {
            try
            {
                using var wake = EventWaitHandle.OpenExisting(WakeEventName);
                wake.Set();
            }
            catch { }
            return;
        }

        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        static void LogFatalException(string kind, Exception? ex)
        {
            if (ex == null) return;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PulseOverlay");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(dir, "error.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {kind}: {ex}\r\n");
            }
            catch { }
        }

        Application.ThreadException += (_, e) => LogFatalException("UIThreadException", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogFatalException("UnhandledException", e.ExceptionObject as Exception);

        var settings = new SettingsService();
        using var audio = new AudioMeterService();
        var shazam = new ShazamService(audio);
        using var lyrics = new LyricsService(settings.SettingsDir);
        using var media = new MediaBridgeService(settings);
        using var jam = new JamService(settings);
        using var tunnel = new TunnelService(settings.SettingsDir);
        using var server = new LocalServerService(settings, media, lyrics, jam);

        using var form = new OverlayForm(settings, audio, shazam, media, lyrics, jam, server, tunnel);

        using var signalThreadCts = new CancellationTokenSource();
        var signalThread = new Thread(() =>
        {
            while (!signalThreadCts.IsCancellationRequested)
            {
                if (showSignal.WaitOne(400))
                {
                    if (!form.IsDisposed && form.IsHandleCreated)
                    {
                        try { form.BeginInvoke(() => form.ShowAndHighlight()); } catch { }
                    }
                }
            }
        }) { IsBackground = true };
        signalThread.Start();

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            tunnel.Dispose();
            form.CleanupTrayIcon();
        };

        if (!settings.Current.Visible)
        {
            _ = form.Handle;
            form.Visible = false;
        }

        try
        {
            Application.Run(form);
        }
        finally
        {
            signalThreadCts.Cancel();
            try { tunnel.Dispose(); } catch { }
            form.CleanupTrayIcon();
        }
    }
}
