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
}
