using System.Diagnostics;
using System.IO;
using Nexus.Core;

namespace NexusIsland.Platform;

/// <summary>
/// Discovers launchable apps: Start-menu shortcuts (.lnk, launched via shell)
/// plus executables on PATH. Scanning is lazy and cached; failures degrade to
/// whatever was found so far.
/// </summary>
internal sealed class LauncherService
{
    private List<LaunchItem>? _cache;

    public IReadOnlyList<LaunchItem> GetItems()
    {
        _cache ??= Scan();
        return _cache;
    }

    public void Invalidate() => _cache = null;

    private static List<LaunchItem> Scan()
    {
        var items = new Dictionary<string, LaunchItem>(StringComparer.OrdinalIgnoreCase);

        void AddShortcut(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (!string.IsNullOrWhiteSpace(name))
            {
                items[path] = new LaunchItem(path, name, path);
            }
        }

        foreach (string dir in StartMenuDirectories())
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (string lnk in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                {
                    AddShortcut(lnk);
                }
            }
            catch { /* skip unreadable folder */ }
        }

        try
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            foreach (string dir in (pathEnv ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (string exe in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
                    {
                        string name = Path.GetFileNameWithoutExtension(exe);
                        string id = "path:" + exe;
                        if (!string.IsNullOrWhiteSpace(name) && !items.ContainsKey(id))
                        {
                            items[id] = new LaunchItem(id, name, exe);
                        }
                    }
                }
                catch { /* skip */ }
            }
        }
        catch { /* PATH scan is best-effort */ }

        return items.Values.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static IEnumerable<string> StartMenuDirectories()
    {
        string user = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs");
        string common = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs");
        yield return user;
        yield return common;
    }

    /// <summary>Launches an item; .lnk files go through the shell association.</summary>
    public bool Launch(LaunchItem item)
    {
        try
        {
            var startInfo = new ProcessStartInfo(item.Target)
            {
                UseShellExecute = true,
            };
            if (!string.IsNullOrEmpty(item.Arguments))
            {
                startInfo.Arguments = item.Arguments;
            }

            Process.Start(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"launcher failed for '{item.Name}': {ex.Message}");
            return false;
        }
    }
}
