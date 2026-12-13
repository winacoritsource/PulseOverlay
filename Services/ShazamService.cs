using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PulseOverlay.Services;

public sealed class ShazamResult
{
    public bool Ok { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public string ShazamUrl { get; set; } = "";
    public string Genre { get; set; } = "";
    public string Error { get; set; } = "";
}

/// <summary>
/// Captures ~5 seconds of system loopback audio via AudioMeterService and recognizes it via shazam_worker.
/// </summary>
public sealed class ShazamService
{
    private readonly AudioMeterService _audio;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public ShazamService(AudioMeterService audio)
    {
        _audio = audio;
    }

    public async Task<ShazamResult> RecognizeAsync(string? lang = null)
    {
        string tempWav = Path.Combine(Path.GetTempPath(), $"pulse_shazam_{Guid.NewGuid():N}.wav");
        string workerLang = AppStrings.IsEnglish(lang) ? "en" : "ru";
        try
        {
            bool exported = _audio.ExportRecentWav(tempWav, 5);
            if (!exported)
            {
                await Task.Delay(2600);
                exported = _audio.ExportRecentWav(tempWav, 5);
            }
            if (!exported)
                return new ShazamResult
                {
                    Ok = false,
                    Error = AppStrings.T(lang,
                        "Не слышно звука в системе. Включите музыку чуть громче и попробуйте снова.",
                        "No system audio detected. Turn the music up a little and try again.")
                };

            string baseDir = AppContext.BaseDirectory;
            string exeWorker = Path.Combine(baseDir, "shazam_worker.exe");
            string pyWorker = Path.Combine(baseDir, "shazam_worker.py");
            if (!File.Exists(pyWorker))
                pyWorker = Path.Combine(Directory.GetCurrentDirectory(), "shazam_worker.py");

            ProcessStartInfo psi;
            if (File.Exists(exeWorker))
            {
                psi = new ProcessStartInfo
                {
                    FileName = exeWorker,
                    Arguments = $"\"{tempWav}\" --lang {workerLang}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
            }
            else if (File.Exists(pyWorker))
            {
                psi = new ProcessStartInfo
                {
                    FileName = "python",
                    Arguments = $"\"{pyWorker}\" \"{tempWav}\" --lang {workerLang}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
            }
            else
            {
                return new ShazamResult
                {
                    Ok = false,
                    Error = AppStrings.T(lang,
                        "Модуль shazam_worker не найден рядом с приложением.",
                        "shazam_worker module was not found next to the application.")
                };
            }

            using var proc = Process.Start(psi);
            if (proc == null)
                return new ShazamResult
                {
                    Ok = false,
                    Error = AppStrings.T(lang,
                        "Не удалось запустить распознавание.",
                        "Failed to start recognition.")
                };

            string stdout = await proc.StandardOutput.ReadToEndAsync();
            string stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            if (string.IsNullOrWhiteSpace(stdout))
                return new ShazamResult
                {
                    Ok = false,
                    Error = string.IsNullOrWhiteSpace(stderr)
                        ? AppStrings.T(lang, "Пустой ответ от Shazam", "Empty response from Shazam")
                        : stderr.Trim()
                };

            var parsed = JsonSerializer.Deserialize<ShazamResult>(stdout.Trim(), JsonOpts);
            if (parsed == null)
                return new ShazamResult
                {
                    Ok = false,
                    Error = AppStrings.T(lang, "Ошибка чтения ответа Shazam", "Failed to read Shazam response")
                };

            if (!parsed.Ok && AppStrings.IsEnglish(lang))
            {
                if (parsed.Error.Contains("слишком тихий", StringComparison.OrdinalIgnoreCase))
                    parsed.Error = "Audio sample is empty or too quiet";
                else if (parsed.Error.Contains("Трек не распознан", StringComparison.OrdinalIgnoreCase))
                    parsed.Error = "Track not recognized — make sure music is playing";
            }
            return parsed;
        }
        catch (Exception ex)
        {
            return new ShazamResult { Ok = false, Error = ex.Message };
        }
        finally
        {
            try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
        }
    }
}
