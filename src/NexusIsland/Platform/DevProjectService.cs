using System.Diagnostics;
using System.IO;
using Nexus.Core;

namespace NexusIsland.Platform;

/// <summary>
/// Reads the development repository for the in-island Dev panel (DEV-1).
/// Repo discovery order:
///   1. DEV-7 user setting (Settings.DevProjectPath) — a git worktree,
///   2. $NEXUS_ISLAND_REPO env override,
///   3. walk up from the island exe directory looking for PROJECT_STATE.md + .git,
///   4. E:\Projects\NexusIsland (this machine's checkout).
/// Everything fails soft: missing repo/files/git yields empty sections ("—" in UI),
/// never fabricated activity. Git is invoked read-only (`git -C &lt;dir&gt; log`), 3s timeout.
/// </summary>
internal sealed class DevProjectService
{
    private readonly Func<string?> _configuredRootPath;
    public sealed record DevSnapshot(
        string? RepoPath,
        DevProjectState State,
        DevBacklogInfo Backlog,
        IReadOnlyList<DevCommit> Commits,
        string? Branch = null,
        int DirtyCount = -1, // -1 = unknown (git unavailable), 0 = clean tree
        int? Ahead = null,   // DEV-4: commits ahead of upstream; null = no upstream/unknown
        int? Behind = null); // DEV-4: commits behind upstream

    /// <summary>DEV-7: <paramref name="configuredRootPath"/> supplies the
    /// user setting (re-read on every Load, so changing it applies at once).</summary>
    public DevProjectService(Func<string?>? configuredRootPath = null)
    {
        _configuredRootPath = configuredRootPath ?? (() => null);
    }

    public static string? FindRepoRoot(string? configuredPath = null)
    {
        // DEV-7: explicit user choice outranks env/walk-up. Criterion is a
        // git worktree (any project), not just this repo's markers.
        if (!string.IsNullOrWhiteSpace(configuredPath) && IsGitWorktree(configuredPath))
        {
            return configuredPath;
        }

        string? fromEnv = Environment.GetEnvironmentVariable("NEXUS_ISLAND_REPO");
        // DEV-7 review: env accepts any worktree too (incl. linked worktrees
        // with a .git FILE) — same leniency as the configured path, so the
        // two explicit overrides never disagree about what a repo is.
        if (!string.IsNullOrWhiteSpace(fromEnv) && IsGitWorktree(fromEnv))
        {
            return fromEnv;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            if (IsRepoRoot(dir.FullName)) return dir.FullName;
            dir = dir.Parent;
        }

        const string fallback = @"E:\Projects\NexusIsland";
        return IsRepoRoot(fallback) ? fallback : null;
    }

    private static bool IsRepoRoot(string path) =>
        Directory.Exists(path)
        && File.Exists(Path.Combine(path, "PROJECT_STATE.md"))
        && Directory.Exists(Path.Combine(path, ".git"));

    // DEV-7: user-picked folders may be ANY git project. A worktree has a
    // .git directory (normal repo) or a .git FILE (linked worktree/submodule
    // pointer) — accept both. Parsing of PROJECT_STATE/BACKLOG is optional
    // per-folder (missing files parse to empty sections, never fake data).
    internal static bool IsGitWorktree(string path) =>
        Directory.Exists(path)
        && (Directory.Exists(Path.Combine(path, ".git"))
            || File.Exists(Path.Combine(path, ".git")));

    public DevSnapshot Load()
    {
        string? configured = null;
        try { configured = _configuredRootPath(); }
        catch (Exception ex) { FileLogger.Write($"dev panel: configured path read failed: {ex.Message}"); }

        string? root = FindRepoRoot(configured);
        if (root is null)
        {
            return new DevSnapshot(null, DevProjectState.Empty,
                new DevBacklogInfo(Array.Empty<DevBacklogItem>(), Array.Empty<DevBacklogItem>()),
                Array.Empty<DevCommit>());
        }

        var state = DevProjectParser.ParseState(ReadOrNull(Path.Combine(root, "PROJECT_STATE.md")));
        var backlog = DevProjectParser.ParseBacklog(ReadOrNull(Path.Combine(root, "BACKLOG.md")));

        // The git calls are independent: run them concurrently so one
        // hung git costs one 3s budget, not stacked budgets (review fix).
        var commitsTask = Task.Run(() => ReadGitLog(root));
        var branchTask = Task.Run(() => ReadGitBranch(root));
        var dirtyTask = Task.Run(() => ReadGitDirtyCount(root));
        var syncTask = Task.Run(() => ReadGitSyncOffset(root));
        try
        {
            Task.WaitAll(commitsTask, branchTask, dirtyTask, syncTask);
        }
        catch (Exception ex)
        {
            FileLogger.Write($"dev panel: git refresh failed: {ex.Message}");
        }

        var (ahead, behind) = syncTask.IsCompletedSuccessfully
            ? syncTask.Result
            : (null, null);
        return new DevSnapshot(root, state, backlog,
            commitsTask.IsCompletedSuccessfully ? commitsTask.Result : Array.Empty<DevCommit>(),
            branchTask.IsCompletedSuccessfully ? branchTask.Result : null,
            dirtyTask.IsCompletedSuccessfully ? dirtyTask.Result : -1,
            ahead,
            behind);
    }

    private static string? ReadOrNull(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex)
        {
            FileLogger.Write($"dev panel read {path} failed: {ex.Message}");
            return null;
        }
    }

    private static IReadOnlyList<DevCommit> ReadGitLog(string root)
    {
        string? output = RunGitReadOnly(root, "log", "--format=%h%x09%s%x09%ct%x09%cr", "-n", "8");
        return output is null
            ? Array.Empty<DevCommit>()
            : DevProjectParser.ParseGitLog(output);
    }

    /// <summary>Current branch via `git rev-parse --abbrev-ref HEAD` (DEV-2); null on any failure.</summary>
    private static string? ReadGitBranch(string root)
    {
        string? output = RunGitReadOnly(root, "rev-parse", "--abbrev-ref", "HEAD");
        return DevProjectParser.ParseBranch(output);
    }

    /// <summary>Uncommitted-change count via `git status --porcelain` (DEV-3);
    /// -1 when git is unavailable so the UI can stay silent instead of claiming clean.
    /// --untracked-files=normal pins the semantics against a user gitconfig
    /// (status.showUntrackedFiles=no would otherwise fabricate a clean tree).</summary>
    private static int ReadGitDirtyCount(string root)
    {
        string? output = RunGitReadOnly(root, "status", "--porcelain", "--untracked-files=normal");
        return output is null ? -1 : DevProjectParser.CountDirtyEntries(output);
    }

    /// <summary>Ahead/behind vs upstream (DEV-4) via the status branch header;
    /// (null, null) when there is no upstream or git failed.</summary>
    private static (int? Ahead, int? Behind) ReadGitSyncOffset(string root)
    {
        string? output = RunGitReadOnly(root, "status", "--porcelain", "--branch", "--untracked-files=normal");
        return DevProjectParser.ParseSyncOffset(output);
    }

    /// <summary>Runs one read-only git command with the panel's 3s budget.
    /// Returns stdout, or null on timeout/failure (stderr is drained by the
    /// runtime but never surfaced — untrusted text stays out of the UI).</summary>
    private static string? RunGitReadOnly(string root, params string[] args)
    {
        string label = args.Length > 0 ? args[0] : "git";
        try
        {
            var startInfo = new ProcessStartInfo("git")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-C");
            startInfo.ArgumentList.Add(root);
            foreach (string arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = Process.Start(startInfo);
            if (process is null) return null;

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync(); // drain: prevents pipe deadlock on chatty stderr
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* exiting anyway */ }
                FileLogger.Write($"dev panel: git {label} timed out");

                // Reap the killed tree and let the pipe reads finish observed,
                // instead of disposing the process under in-flight reads.
                try { process.WaitForExit(1000); } catch { /* already gone */ }
                Task.WhenAny(outputTask, Task.Delay(500)).GetAwaiter().GetResult();
                Task.WhenAny(errorTask, Task.Delay(500)).GetAwaiter().GetResult();
                return null;
            }

            if (process.ExitCode != 0)
            {
                FileLogger.Write($"dev panel: git {label} exited {process.ExitCode}");
                return null;
            }

            return outputTask.Result;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"dev panel git {label} failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Task.Run wrapper: file+git I/O must stay off the UI thread.</summary>
    public async Task<DevSnapshot> LoadAsync() => await Task.Run(Load);
}
