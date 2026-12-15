using System.Text.Json;

namespace Nexus.Core;

/// <summary>Release channel an update belongs to.</summary>
public enum UpdateChannel
{
    Stable,
    Preview,
    Dev,
}

public static class AppVersionInfo
{
    public const string Current = "0.1.0";
}

/// <summary>
/// Builds the tray tooltip text (SYS-13): product name + version. The classic
/// NotifyIcon limit was 63 characters (.NET 6+ allows 127); clamped to 63
/// conservatively — longer inputs are truncated with an ellipsis. Control
/// characters are replaced with spaces and the version falls back to
/// <see cref="AppVersionInfo.Current"/> when unusable.
/// </summary>
public static class TrayTooltipText
{
    public const int MaxLength = 63;

    public static string Format(string? version)
    {
        string clean = string.IsNullOrWhiteSpace(version)
            ? AppVersionInfo.Current
            : new string(version.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (clean.Length == 0)
        {
            clean = AppVersionInfo.Current;
        }

        string text = $"Nexus Island v{clean}";
        if (text.Length <= MaxLength)
        {
            return text;
        }

        int cut = MaxLength - 1;
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--; // never split a surrogate pair at the truncation point
        }

        return text[..cut] + "…";
    }
}

/// <summary>
/// Compares dotted version strings such as "0.1.0" or "1.0.0-dev.2".
/// Core parts compare by their leading numeric prefix (missing parts count as 0);
/// on an equal core a release without a prerelease beats one with a prerelease.
/// </summary>
public static class VersionComparer
{
    public static int Compare(string? a, string? b)
    {
        var (coreA, prereleaseA) = Split(string.IsNullOrWhiteSpace(a) ? "0" : a);
        var (coreB, prereleaseB) = Split(string.IsNullOrWhiteSpace(b) ? "0" : b);

        int length = Math.Max(coreA.Length, coreB.Length);
        for (int i = 0; i < length; i++)
        {
            long partA = i < coreA.Length ? coreA[i] : 0;
            long partB = i < coreB.Length ? coreB[i] : 0;
            if (partA != partB)
                return partA < partB ? -1 : 1;
        }

        if (prereleaseA is null && prereleaseB is null)
            return 0;
        if (prereleaseA is null)
            return 1;
        if (prereleaseB is null)
            return -1;

        int rankA = PrereleaseRank(prereleaseA);
        int rankB = PrereleaseRank(prereleaseB);
        if (rankA != rankB)
            return rankA < rankB ? -1 : 1;

        return ComparePrerelease(prereleaseA, prereleaseB);
    }

    /// <summary>
    /// A version is valid when it starts with a digit, contains at least one digit,
    /// consists only of letters, digits, '.' and '-', does not start or end with
    /// '.' or '-', and has no ".." substring. No trimming is performed.
    /// </summary>
    public static bool IsValid(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;
        if (!char.IsDigit(version[0]))
            return false;
        if (version[^1] == '.' || version[^1] == '-')
            return false;
        if (version.Contains(".."))
            return false;

        bool hasDigit = false;
        foreach (char c in version)
        {
            if (char.IsDigit(c))
                hasDigit = true;
            else if (!char.IsLetter(c) && c != '.' && c != '-')
                return false;
        }

        return hasDigit;
    }

    private static (long[] Core, string? Prerelease) Split(string version)
    {
        int dash = version.IndexOf('-');
        string core = dash >= 0 ? version[..dash] : version;
        string? prerelease = dash >= 0 ? version[(dash + 1)..] : null;

        string[] parts = core.Split('.');
        var numbers = new long[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            numbers[i] = LeadingNumber(parts[i]);

        return (numbers, prerelease);
    }

    private static long LeadingNumber(string part)
    {
        long value = 0;
        foreach (char c in part)
        {
            if (!char.IsDigit(c))
                break;
            if (value <= (long.MaxValue - (c - '0')) / 10)
                value = value * 10 + (c - '0');
        }

        return value;
    }

    /// <summary>
    /// Segment-wise prerelease compare ("rc.10" &gt; "rc.2"): segments split on
    /// '.'/'-', both-numeric segments compare numerically, numeric sorts before
    /// alphanumeric, shorter list sorts first on a common prefix.
    /// </summary>
    private static int ComparePrerelease(string a, string b)
    {
        string[] partsA = a.Split('.', '-');
        string[] partsB = b.Split('.', '-');
        int length = Math.Max(partsA.Length, partsB.Length);
        for (int i = 0; i < length; i++)
        {
            if (i >= partsA.Length)
                return -1;
            if (i >= partsB.Length)
                return 1;

            int c = CompareSegment(partsA[i], partsB[i]);
            if (c != 0)
                return c;
        }

        return 0;
    }

    private static int CompareSegment(string a, string b)
    {
        bool numA = IsNumeric(a);
        bool numB = IsNumeric(b);
        if (numA && numB)
        {
            // Overflow-free numeric compare: strip leading zeros, longer wins.
            string ta = a.TrimStart('0');
            string tb = b.TrimStart('0');
            if (ta.Length != tb.Length)
                return ta.Length < tb.Length ? -1 : 1;
            return Math.Sign(string.CompareOrdinal(ta, tb));
        }

        if (numA)
            return -1;
        if (numB)
            return 1;
        return Math.Sign(string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsNumeric(string s) => s.Length > 0 && s.All(char.IsDigit);

    private static int PrereleaseRank(string prerelease)
    {
        int length = 0;
        while (length < prerelease.Length && char.IsLetter(prerelease[length]))
            length++;

        return prerelease[..length].ToLowerInvariant() switch
        {
            "dev" => 0,
            "preview" => 1,
            "rc" => 2,
            _ => 3,
        };
    }
}

/// <summary>Parsed update manifest as published by the update source.</summary>
public sealed record UpdateManifest(
    string Version,
    UpdateChannel Channel,
    string? Url,
    string? Sha256,
    string? Notes);

public static class UpdateManifestParser
{
    public static bool TryParse(string? json, out UpdateManifest? manifest)
    {
        manifest = null;
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (!root.TryGetProperty("version", out JsonElement versionElement) ||
                versionElement.ValueKind != JsonValueKind.String)
                return false;

            string? version = versionElement.GetString();
            if (string.IsNullOrWhiteSpace(version) || !VersionComparer.IsValid(version))
                return false;

            manifest = new UpdateManifest(
                version,
                ParseChannel(root),
                GetOptionalString(root, "url"),
                GetOptionalString(root, "sha256"),
                GetOptionalString(root, "notes"));
            return true;
        }
        catch (Exception)
        {
            manifest = null;
            return false;
        }
    }

    private static UpdateChannel ParseChannel(JsonElement root)
    {
        if (!root.TryGetProperty("channel", out JsonElement element) ||
            element.ValueKind != JsonValueKind.String)
            return UpdateChannel.Stable;

        return element.GetString()?.Trim().ToLowerInvariant() switch
        {
            "preview" => UpdateChannel.Preview,
            "dev" => UpdateChannel.Dev,
            _ => UpdateChannel.Stable,
        };
    }

    private static string? GetOptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement element) ||
            element.ValueKind != JsonValueKind.String)
            return null;

        string? value = element.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

public static class UpdatePlanner
{
    public static UpdateManifest? Select(string currentVersion, UpdateChannel channel, UpdateManifest? manifest)
    {
        if (manifest is null)
            return null;
        if (manifest.Channel != channel)
            return null;
        if (string.IsNullOrWhiteSpace(manifest.Url))
            return null;
        if (VersionComparer.Compare(manifest.Version, currentVersion) <= 0)
            return null;

        return manifest;
    }
}
