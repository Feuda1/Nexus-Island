namespace Nexus.Core;

/// <summary>Parsed view of PROJECT_STATE.md (DEV-1). Missing sections stay null — never fabricated.</summary>
public sealed record DevProjectState(
    string? LastCompletedTask,
    string? CurrentTask,
    IReadOnlyList<string> Priorities,
    IReadOnlyList<string> KnownProblems)
{
    public static DevProjectState Empty { get; } = new(null, null, Array.Empty<string>(), Array.Empty<string>());
}

/// <summary>Parsed view of BACKLOG.md.</summary>
public sealed record DevBacklogInfo(
    IReadOnlyList<DevBacklogItem> OpenItems,
    IReadOnlyList<DevBacklogItem> DoneItems);

public sealed record DevBacklogItem(string Id, string Title, string Status);

/// <summary>One git commit line. DEV-6: <see cref="CommittedAt"/> carries the
/// committer timestamp (%ct) so the card can render a Russian relative age;
/// <see cref="RelativeDate"/> keeps git's own %cr text as the fallback.</summary>
public sealed record DevCommit(string Hash, string Subject, string RelativeDate, DateTimeOffset? CommittedAt = null);

/// <summary>
/// One-line commit subject for the dev card (DEV-5): git subjects are
/// unbounded free text and the card's TextWrapping would otherwise let a
/// single long subject wrap across several lines. Subjects longer than
/// <see cref="MaxLength"/> are clamped with a trailing ellipsis on a
/// surrogate-pair boundary (never splitting a pair); a missing
/// subject renders as an honest placeholder instead of a blank field.
/// </summary>
public static class CommitSubjectFormatter
{
    public const int MaxLength = 56;

    public const string EmptySubject = "(без описания)";

    public static string Format(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return EmptySubject;
        }

        string trimmed = subject.Trim();
        if (trimmed.Length <= MaxLength)
        {
            return trimmed;
        }

        int budget = MaxLength - 1; // reserve one char for the ellipsis
        int cut = budget;
        while (cut > 0 && char.IsLowSurrogate(trimmed[cut]))
        {
            cut--; // never split a surrogate pair at the boundary
        }

        return trimmed[..cut].TrimEnd() + "…";
    }
}

/// <summary>
/// DEV-9: one-line repository summary for the Home page. Built ONLY from
/// snapshot facts the Dev card already shows (branch, dirty count, open
/// backlog count); "" hides the line — no repo, no fabricated status.
/// Unknown dirty (-1: git unavailable) is omitted, never reported as clean;
/// unknown branch (null/blank) falls back to "ветка: —" only when other real
/// facts exist. Sync offset stays Dev-card-only (too much for one line).
/// </summary>
public static class DevSummaryFormatter
{
    public static string Format(string? branch, int dirtyCount, int openBacklogCount)
    {
        // One-line contract: control chars from any upstream shape become
        // spaces (a literal \n would break the single-line layout).
        string? cleanBranch = branch is null
            ? null
            : new string(branch.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        string branchPart = string.IsNullOrWhiteSpace(cleanBranch) ? "ветка: —" : $"ветка: {cleanBranch}";
        string dirtyPart = dirtyCount switch
        {
            0 => "чисто",
            > 0 => $"изменений: {dirtyCount}",
            _ => string.Empty, // -1 unknown (git unavailable) — omit, never claim clean
        };
        string backlogPart = openBacklogCount > 0 ? $"открыто задач: {openBacklogCount}" : string.Empty;

        // No facts at all (blank branch, dirty unknown, no open items) → "".
        if (string.IsNullOrWhiteSpace(cleanBranch) && dirtyCount < 0 && openBacklogCount <= 0)
        {
            return string.Empty;
        }

        var parts = new[] { branchPart, dirtyPart, backlogPart }
            .Where(p => p.Length > 0)
            .ToArray();
        return "Репозиторий: " + string.Join(" · ", parts);
    }
}

/// <summary>
/// Pure parsers over the project's own markdown/git output (DEV-1).
/// The shell feeds file contents in; nothing here touches disk or processes,
/// so everything is unit-testable with literal fixtures.
/// </summary>
public static class DevProjectParser
{
    public static DevProjectState ParseState(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return DevProjectState.Empty;
        }

        string? lastCompleted = FirstBulletAfter(markdown, "Последняя завершённая задача");
        string? currentTask = FirstBulletAfter(markdown, "Текущая задача");
        var priorities = BulletsAfter(markdown, "Ближайшие приоритеты");
        var problems = BulletsAfter(markdown, "Известные проблемы");
        return new DevProjectState(lastCompleted, currentTask, priorities, problems);
    }

    public static DevBacklogInfo ParseBacklog(string? markdown)
    {
        var open = new List<DevBacklogItem>();
        var done = new List<DevBacklogItem>();
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return new DevBacklogInfo(open, done);
        }

        foreach (string rawLine in markdown.Split('\n'))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith("-", StringComparison.Ordinal))
            {
                continue;
            }

            // Item lines look like: - **KI-1 P0** — title...  or  - **KI-1 P0** — DONE ...
            int boldStart = line.IndexOf("**", StringComparison.Ordinal);
            int boldEnd = boldStart < 0 ? -1 : line.IndexOf("**", boldStart + 2, StringComparison.Ordinal);
            if (boldStart < 0 || boldEnd < 0)
            {
                continue;
            }

            string idPart = line[(boldStart + 2)..boldEnd].Trim();
            string id = idPart.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            if (id.Length == 0 || !id.Any(char.IsLetter) || !id.Any(char.IsDigit))
            {
                continue;
            }

            string rest = line[(boldEnd + 2)..].TrimStart('—', '-', ' ');
            bool isDone = rest.StartsWith("DONE", StringComparison.OrdinalIgnoreCase)
                          || idPart.Contains("DONE", StringComparison.OrdinalIgnoreCase);
            var item = new DevBacklogItem(id, rest, isDone ? "DONE" : "TODO");
            (isDone ? done : open).Add(item);
        }

        return new DevBacklogInfo(open, done);
    }

    /// <summary>
    /// Parses `git rev-parse --abbrev-ref HEAD` output (DEV-2): a branch name,
    /// or "HEAD" in detached state. Returns null for empty/garbage output —
    /// the UI then shows an honest "—" instead of a fabricated branch.
    /// </summary>
    public static string? ParseBranch(string? output, bool detachedHeadIsBranch = true)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        string branch = output.Trim().Split('\n')[0].Trim();
        if (branch.Length == 0 || branch.Contains(' ') || branch.Contains('\t'))
        {
            return null;
        }

        if (!detachedHeadIsBranch && string.Equals(branch, "HEAD", StringComparison.Ordinal))
        {
            return null;
        }

        return branch;
    }

    /// <summary>
    /// Counts entries in `git status --porcelain` output (DEV-3): one changed
    /// path per line. Null/empty output (clean tree or failed command) counts
    /// as 0 here — the caller distinguishes "unknown" (null output) itself.
    /// </summary>
    public static int CountDirtyEntries(string? porcelainOutput)
    {
        if (string.IsNullOrWhiteSpace(porcelainOutput))
        {
            return 0;
        }

        int count = 0;
        foreach (string rawLine in porcelainOutput.Split('\n'))
        {
            if (!string.IsNullOrWhiteSpace(rawLine))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Ahead/behind counts vs the upstream branch (DEV-4), parsed from the
    /// `git status --porcelain --branch` header line. Both counts are null
    /// when the branch has no upstream (or the output is not a status
    /// header) — silence beats a fabricated "0/0".
    /// </summary>
    public static (int? Ahead, int? Behind) ParseSyncOffset(string? porcelainBranchOutput)
    {
        if (string.IsNullOrWhiteSpace(porcelainBranchOutput))
        {
            return (null, null);
        }

        string header = porcelainBranchOutput.Trim().Split('\n')[0].Trim();
        if (!header.StartsWith("## ", StringComparison.Ordinal))
        {
            return (null, null);
        }

        int? ahead = ExtractCount(header, "ahead ");
        int? behind = ExtractCount(header, "behind ");
        return (ahead, behind);
    }

    private static int? ExtractCount(string text, string marker)
    {
        // Keep searching past digit-less matches: an upstream literally
        // named "origin/ahead" puts "ahead " before the bracket, and the
        // real count sits in the "[ahead N]" suffix after it (DEV-4 review).
        int from = 0;
        while (true)
        {
            int i = text.IndexOf(marker, from, StringComparison.Ordinal);
            if (i < 0)
            {
                return null;
            }

            int start = i + marker.Length;
            int end = start;
            while (end < text.Length && char.IsDigit(text[end]))
            {
                end++;
            }

            if (end > start)
            {
                return int.TryParse(text[start..end], out int value) ? value : null;
            }

            from = start;
        }
    }

    /// <summary>
    /// Parses `git log --format=%h%x09%s%x09%ct%x09%cr` lines (tab-separated).
    /// DEV-6: part[2] is the committer unix timestamp (%ct) when it parses
    /// as a non-negative integer within DateTimeOffset range; anything else
    /// (legacy %cr text, garbage, negative) leaves CommittedAt null and the
    /// third field is kept as the RelativeDate fallback verbatim.
    /// </summary>
    public static IReadOnlyList<DevCommit> ParseGitLog(string? output, int max = 8)
    {
        var result = new List<DevCommit>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return result;
        }

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            string hash = parts[0].Trim();
            string subject = parts[1].Trim();
            string third = parts[2].Trim();
            DateTimeOffset? committedAt = TryParseUnixStamp(third);
            // The %cr fallback lives in part[3] on new-format lines — prefer
            // it whenever 4+ fields exist, even if the stamp is garbage
            // (a bad %ct must not replace the real fallback with itself).
            // Legacy 3-field lines keep part[2] as the fallback text.
            string relativeDate = parts.Length > 3
                ? parts[3].Trim()
                : committedAt is not null ? string.Empty : third;
            result.Add(new DevCommit(hash, subject, relativeDate, committedAt));
            if (result.Count >= max) break;
        }

        return result;
    }

    private static DateTimeOffset? TryParseUnixStamp(string text)
    {
        if (!long.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long seconds)
            || seconds < 0)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? FirstBulletAfter(string markdown, string heading)
    {
        var bullets = BulletsAfter(markdown, heading);
        return bullets.FirstOrDefault();
    }

    /// <summary>Bullet lines ("- ...") under a "## Heading" section, until the next heading.</summary>
    private static IReadOnlyList<string> BulletsAfter(string markdown, string heading)
    {
        var bullets = new List<string>();
        bool inSection = false;
        foreach (string rawLine in markdown.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("##", StringComparison.Ordinal))
            {
                if (inSection) break;
                inSection = line.Contains(heading, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inSection) continue;

            string? text = null;
            if (line.StartsWith("-", StringComparison.Ordinal))
            {
                text = line.TrimStart('-', ' ').Trim();
            }
            else
            {
                // Numbered list items ("1. ...") used for priorities in PROJECT_STATE.md.
                int dot = line.IndexOf(". ", StringComparison.Ordinal);
                if (dot > 0 && dot <= 3 && line[..dot].All(char.IsDigit))
                {
                    text = line[(dot + 2)..].Trim();
                }
            }

            if (!string.IsNullOrEmpty(text))
            {
                bullets.Add(text);
            }
        }

        return bullets;
    }
}
