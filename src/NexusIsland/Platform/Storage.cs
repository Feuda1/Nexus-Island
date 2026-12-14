using System.IO;
using System.Text.Json;
using Nexus.Core;

namespace NexusIsland.Platform;

/// <summary>App data location: %APPDATA%\NexusIsland (settings, clipboard, logs).</summary>
internal static class AppPaths
{
    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NexusIsland");

    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string ClipboardFile => Path.Combine(Root, "clipboard.json");
    public static string LogFile => Path.Combine(Root, "logs", "nexus.log");
}

/// <summary>JSON settings persistence. Never stores secrets. Atomic-ish write via temp file.</summary>
internal sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public IslandSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var json = File.ReadAllText(AppPaths.SettingsFile);
                var settings = JsonSerializer.Deserialize<IslandSettings>(json);
                if (settings is not null)
                {
                    return settings.Sanitized();
                }
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"settings load failed: {ex.Message}");
        }

        return new IslandSettings();
    }

    public void Save(IslandSettings settings)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            string tmp = AppPaths.SettingsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings.Sanitized(), Options));
            File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
        }
        catch (Exception ex)
        {
            FileLogger.Write($"settings save failed: {ex.Message}");
        }
    }
}

/// <summary>Clipboard persistence (JSON). Retention pruning happens in Core.</summary>
internal sealed class ClipboardStore
{
    public void Save(ClipboardHistory history)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            var options = new JsonSerializerOptions { WriteIndented = false };
            File.WriteAllText(AppPaths.ClipboardFile, JsonSerializer.Serialize(history.Entries, options));
        }
        catch (Exception ex)
        {
            FileLogger.Write($"clipboard save failed: {ex.Message}");
        }
    }

    public List<ClipboardEntry> Load()
    {
        try
        {
            if (File.Exists(AppPaths.ClipboardFile))
            {
                var list = JsonSerializer.Deserialize<List<ClipboardEntry>>(File.ReadAllText(AppPaths.ClipboardFile));
                return list ?? new List<ClipboardEntry>();
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"clipboard load failed: {ex.Message}");
        }

        return new List<ClipboardEntry>();
    }
}

/// <summary>Minimal append-only file logger with size-based trimming.</summary>
internal static class FileLogger
{
    private static readonly object Gate = new();
    private const long MaxBytes = 2 * 1024 * 1024;

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.LogFile)!);
                if (File.Exists(AppPaths.LogFile) && new FileInfo(AppPaths.LogFile).Length > MaxBytes)
                {
                    File.Copy(AppPaths.LogFile, AppPaths.LogFile + ".bak", overwrite: true);
                    File.WriteAllText(AppPaths.LogFile, string.Empty);
                }

                File.AppendAllText(AppPaths.LogFile, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never crash the island.
        }
    }

    public static string? LastCrashHint()
    {
        try
        {
            if (!File.Exists(AppPaths.LogFile)) return null;
            var lines = File.ReadAllLines(AppPaths.LogFile);
            return lines.LastOrDefault(l => l.Contains("UNHANDLED", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>HKCU Run-key autostart (per-user, no admin rights needed).</summary>
internal static class AutoStartManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "NexusIsland";

    public static void SetEnabled(bool enabled)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
            ?? Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (key is null) return;

        if (enabled)
        {
            string exe = Environment.ProcessPath ?? string.Empty;
            if (!string.IsNullOrEmpty(exe))
            {
                key.SetValue(ValueName, $"\"{exe}\"");
            }
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    public static bool IsEnabled()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is not null;
    }
}
