using System.Diagnostics;
using System.IO;
using Nexus.Core;

namespace NexusIsland.Platform;

/// <summary>
/// Reads the Nexus Island development repository for the in-island Dev panel (DEV-1).
/// Repo discovery order (no configuration needed):
///   1. $NEXUS_ISLAND_REPO env override,
///   2. walk up from the island exe directory looking for PROJECT_STATE.md + .git,
///   3. E:\Projects\NexusIsland (this machine's checkout).
/// Everything fails soft: missing repo/files/git yields empty sections ("—" in UI),
/// never fabricated activity. Git is invoked read-only (`git -C &lt;dir&gt; log`), 3s timeout.
/// </summary>
internal sealed class DevProjectService
{
    public sealed record DevSnapshot(
        string? RepoPath,
        DevProjectState State,
        DevBacklogInfo Backlog,
        IReadOnlyList<DevCommit> Commits);

    public static string? FindRepoRoot()
    {
        string? fromEnv = Environment.GetEnvironmentVariable("NEXUS_ISLAND_REPO");
        if (!string.IsNullOrWhiteSpace(fromEnv) && IsRepoRoot(fromEnv))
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

    public DevSnapshot Load()
    {
        string? root = FindRepoRoot();
        if (root is null)
        {
            return new DevSnapshot(null, DevProjectState.Empty,
                new DevBacklogInfo(Array.Empty<DevBacklogItem>(), Array.Empty<DevBacklogItem>()),
                Array.Empty<DevCommit>());
        }

        var state = DevProjectParser.ParseState(ReadOrNull(Path.Combine(root, "PROJECT_STATE.md")));
        var backlog = DevProjectParser.ParseBacklog(ReadOrNull(Path.Combine(root, "BACKLOG.md")));
        var commits = ReadGitLog(root);
        return new DevSnapshot(root, state, backlog, commits);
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
            startInfo.ArgumentList.Add("log");
            startInfo.ArgumentList.Add("--format=%h%x09%s%x09%cr");
            startInfo.ArgumentList.Add("-n");
            startInfo.ArgumentList.Add("8");

            using var process = Process.Start(startInfo);
            if (process is null) return Array.Empty<DevCommit>();

            var outputTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* exiting anyway */ }
                FileLogger.Write("dev panel: git log timed out");
                return Array.Empty<DevCommit>();
            }

            return DevProjectParser.ParseGitLog(outputTask.Result);
        }
        catch (Exception ex)
        {
            FileLogger.Write($"dev panel git log failed: {ex.Message}");
            return Array.Empty<DevCommit>();
        }
    }

    /// <summary>Task.Run wrapper: file+git I/O must stay off the UI thread.</summary>
    public async Task<DevSnapshot> LoadAsync() => await Task.Run(Load);
}
