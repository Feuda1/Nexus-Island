namespace Nexus.Core;

/// <summary>
/// Display label for the foreground application (PER-1). Privacy by design:
/// only the process NAME is ever used — window titles are never read, shown,
/// or logged. The formatter is pure so the mapping/sanitizing is testable.
/// </summary>
public static class ForegroundLabel
{
    private const int MaxLength = 32;

    private static readonly Dictionary<string, string> FriendlyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["explorer"] = "Проводник",
        ["chrome"] = "Chrome",
        ["msedge"] = "Edge",
        ["firefox"] = "Firefox",
        ["code"] = "VS Code",
        ["devenv"] = "Visual Studio",
        ["obs64"] = "OBS",
        ["steam"] = "Steam",
        ["discord"] = "Discord",
        ["spotify"] = "Spotify",
        ["telegram"] = "Telegram",
        ["whatsapp"] = "WhatsApp",
        ["player"] = "Плеер",
    };

    /// <summary>
    /// Short display name for a process name (a bare name, a path, or a name
    /// with ".exe" are all accepted). Returns "" for null/blank input so the
    /// caller can keep the previous label. Unknown names keep their original
    /// casing with control characters removed.
    /// </summary>
    public static string Format(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        string name = processName.Trim();
        int separator = name.LastIndexOfAny(new[] { '/', '\\' });
        if (separator >= 0)
        {
            name = name[(separator + 1)..];
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        if (FriendlyNames.TryGetValue(name, out string? friendly))
        {
            return friendly;
        }

        // Keep letters/digits/space/-/_/. — strip everything else (controls,
        // punctuation from unexpected names), collapse runs of spaces.
        var chars = new List<char>(name.Length);
        bool lastWasSpace = true; // also trims leading space
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                chars.Add(c);
                lastWasSpace = false;
            }
            else if (c == ' ' && !lastWasSpace)
            {
                chars.Add(c);
                lastWasSpace = true;
            }
        }

        string cleaned = new string(chars.ToArray()).TrimEnd(' ', '.');
        if (cleaned.Length > MaxLength)
        {
            cleaned = cleaned[..MaxLength].TrimEnd(' ', '.');
        }

        return cleaned;
    }

    /// <summary>
    /// Display name for a media session's source app (MED-3): SMTC reports
    /// an AppUserModelId (often a packaged-app id like
    /// "Microsoft.ZuneMusic_8wekyb3d8bbwe!App" or a plain process name);
    /// take the human part before "!" and run it through the same friendly
    /// map + sanitizer as the foreground label. No window titles involved.
    /// </summary>
    public static string FormatSourceApp(string? appUserModelId)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId))
        {
            return string.Empty;
        }

        string head = appUserModelId.Trim().Split('!')[0];
        // Packaged AUMIDs look like "Publisher.AppName_<publisher-hash>":
        // drop the publisher prefix and the hash suffix to reach the app
        // name ("Microsoft.ZuneMusic_8wekyb3d8bbwe" → "ZuneMusic").
        int firstDot = head.IndexOf('.');
        if (firstDot >= 0 && head.IndexOf('_', firstDot) > firstDot)
        {
            head = head[(firstDot + 1)..];
            int underscore = head.IndexOf('_');
            if (underscore >= 0)
            {
                head = head[..underscore];
            }
        }

        return Format(head);
    }

    /// <summary>
    /// Compact Russian session length for the gaming label (GAM-2):
    /// under a minute → "" (the caller shows the bare label), then
    /// "N минута/минуты/минут", and from an hour up "H час… M минута…"
    /// with the zero-minute part omitted. Negative spans also yield "".
    /// </summary>
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromMinutes(1))
        {
            return string.Empty;
        }

        long totalMinutes = (long)duration.TotalMinutes;
        if (totalMinutes < 60)
        {
            return $"{totalMinutes} {Plural(totalMinutes, "минута", "минуты", "минут")}";
        }

        long hours = totalMinutes / 60;
        long minutes = totalMinutes % 60;
        string hourText = $"{hours} {Plural(hours, "час", "часа", "часов")}";
        return minutes == 0
            ? hourText
            : $"{hourText} {minutes} {Plural(minutes, "минута", "минуты", "минут")}";
    }

    private static string Plural(long n, string one, string few, string many)
    {
        long mod10 = n % 10;
        long mod100 = n % 100;
        if (mod10 == 1 && mod100 != 11)
        {
            return one;
        }

        if (mod10 is >= 2 and <= 4 && mod100 is not (>= 12 and <= 14))
        {
            return few;
        }

        return many;
    }
}
