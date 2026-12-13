using System;

namespace PulseOverlay.Services;

/// <summary>
/// Centralized lightweight Russian/English string helper for backend services and tray UI.
/// </summary>
internal static class AppStrings
{
    public static bool IsEnglish(string? lang) =>
        (lang ?? "").Trim().StartsWith("en", StringComparison.OrdinalIgnoreCase);

    public static string T(string? lang, string ru, string en) =>
        IsEnglish(lang) ? en : ru;
}
