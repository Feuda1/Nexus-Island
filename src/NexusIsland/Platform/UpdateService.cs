using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Nexus.Core;

namespace NexusIsland.Platform;

internal enum UpdateStartupGuardResult
{
    None,
    PendingFirstRun,
    RestoredAfterCrash,
    RestoreFailed,
}

/// <summary>
/// Self-update plumbing (UPD-1). Flow: check the channel manifest on GitHub,
/// download the release zip, verify SHA-256, extract to a staged folder, then
/// apply by rename-swapping files next to the running exe (renaming a loaded
/// exe/dll is allowed on Windows; overwriting is not). Every applied file is
/// first moved into a timestamped backup, so rollback is a swap back. A
/// "pending verification" marker protects against crash loops: if the first
/// run of a new version dies before the main window loads, the next launch
/// restores the backup and exits instead of looping.
/// </summary>
internal sealed class UpdateService
{
    private const int MaxDownloadBytes = 200 * 1024 * 1024;
    private const long MaxExtractedBytes = 1024L * 1024 * 1024;
    private const string AddedListFileName = ".added.txt";

    private readonly string _updatesDir;
    private readonly string _targetDir;

    public UpdateService(string? updatesDir = null, string? targetDir = null)
    {
        _updatesDir = updatesDir ?? AppPaths.UpdatesDir;
        _targetDir = targetDir ?? AppContext.BaseDirectory;
    }

    public string StageDir => Path.Combine(_updatesDir, "staged");
    public string BackupRoot => Path.Combine(_updatesDir, "backup");
    private string PendingMarkerPath => Path.Combine(_updatesDir, "pending.json");
    private string StagedVersionPath => Path.Combine(_updatesDir, "staged-version.txt");

    public static string ManifestUrl(UpdateChannel channel) => channel switch
    {
        UpdateChannel.Preview => "https://raw.githubusercontent.com/Feuda1/Nexus-Island/main/updates/preview.json",
        UpdateChannel.Dev => "https://raw.githubusercontent.com/Feuda1/Nexus-Island/main/updates/dev.json",
        _ => "https://raw.githubusercontent.com/Feuda1/Nexus-Island/main/updates/stable.json",
    };

    /// <summary>Fetches the channel manifest; returns it only when it offers a newer version.</summary>
    public async Task<UpdateManifest?> CheckAsync(UpdateChannel channel, CancellationToken cancellationToken = default)
    {
        string json;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            json = await http.GetStringAsync(ManifestUrl(channel), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Сервер обновлений не ответил вовремя.");
        }

        if (!UpdateManifestParser.TryParse(json, out UpdateManifest? manifest))
        {
            return null;
        }

        return UpdatePlanner.Select(AppVersionInfo.Current, channel, manifest);
    }

    /// <summary>Downloads the release zip, verifies SHA-256 when present, stages it. Returns the version.</summary>
    public async Task<string> DownloadAndStageAsync(UpdateManifest manifest, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(manifest.Url))
        {
            throw new InvalidOperationException("В манифесте обновления нет адреса загрузки.");
        }

        // Integrity gate is mandatory: a manifest without a checksum is rejected
        // before any download happens.
        if (string.IsNullOrWhiteSpace(manifest.Sha256))
        {
            throw new InvalidOperationException("Манифест обновления не содержит контрольной суммы — загрузка отклонена.");
        }

        byte[] bytes;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            // Infinite HttpClient timeout: the linked CTS is the real deadline
            // (the default 100s cap would kill slow downloads mid-body).
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            await using Stream stream = await http.GetStreamAsync(manifest.Url, linked.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            byte[] buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, linked.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxDownloadBytes)
                {
                    throw new InvalidOperationException("Файл обновления превышает допустимый размер.");
                }

                await ms.WriteAsync(buffer.AsMemory(0, read), linked.Token).ConfigureAwait(false);
            }

            bytes = ms.ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Превышено время ожидания загрузки обновления.");
        }

        string actual = Convert.ToHexString(SHA256.HashData(bytes));
        if (!actual.Equals(manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Контрольная сумма загрузки не совпала — обновление отклонено.");
        }

        Directory.CreateDirectory(_updatesDir);
        string zipPath = Path.Combine(_updatesDir, "download.zip");
        File.WriteAllBytes(zipPath, bytes);
        try
        {
            StageFromZip(zipPath);
        }
        finally
        {
            try { File.Delete(zipPath); } catch { /* best effort */ }
        }

        File.WriteAllText(StagedVersionPath, manifest.Version);
        return manifest.Version;
    }

    /// <summary>Extracts a release zip into the stage folder (path traversal guarded, size capped).</summary>
    public void StageFromZip(string zipPath)
    {
        ClearStage();
        Directory.CreateDirectory(StageDir);
        string stageFull = Path.GetFullPath(StageDir);
        string prefix = stageFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            long extracted = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string dest = Path.GetFullPath(Path.Combine(StageDir, entry.FullName));
                bool inside = dest.Equals(stageFull, StringComparison.OrdinalIgnoreCase)
                    || dest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                if (!inside)
                {
                    throw new InvalidOperationException($"Запись архива выходит за целевую папку: {entry.FullName}");
                }

                extracted += entry.Length;
                if (extracted > MaxExtractedBytes)
                {
                    throw new InvalidOperationException("Обновление превышает допустимый размер после распаковки.");
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(dest);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
            }
        }
        catch
        {
            // Never leave a half-extracted stage behind.
            ClearStage();
            throw;
        }
    }

    internal void ClearStage()
    {
        try
        {
            if (Directory.Exists(StageDir))
            {
                Directory.Delete(StageDir, recursive: true);
            }
        }
        catch
        {
            // Best effort: a locked leftover is cleaned on the next stage.
        }

        try { File.Delete(StagedVersionPath); } catch { /* best effort */ }
    }

    public bool HasStagedUpdate =>
        Directory.Exists(StageDir) && Directory.EnumerateFiles(StageDir, "*", SearchOption.AllDirectories).Any();

    public string? StagedVersion
    {
        get
        {
            try
            {
                return File.Exists(StagedVersionPath) ? File.ReadAllText(StagedVersionPath).Trim() : null;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Swaps staged files into the target dir, backing up every replaced file.
    /// The pending marker (phase "applying") is written BEFORE the first move,
    /// so a crash mid-swap is recoverable by StartupGuard; it flips to "ready"
    /// only after the swap completes.
    /// </summary>
    public string ApplyStaged(string version)
    {
        if (!HasStagedUpdate)
        {
            throw new InvalidOperationException("Нет подготовленного обновления.");
        }

        string backupDir = Path.Combine(BackupRoot, DateTime.Now.ToString("yyyyMMddHHmmssfff"));
        Directory.CreateDirectory(backupDir);
        WritePendingMarker(new PendingMarker(version, backupDir, Attempts: 0, Phase: "applying"));
        SwapIntoPlace(StageDir, backupDir);
        WritePendingMarker(new PendingMarker(version, backupDir, Attempts: 0, Phase: "ready"));
        ClearStage();
        return backupDir;
    }

    public bool HasBackup => LatestBackupDir() is not null;

    public string? LatestBackupDir()
    {
        if (!Directory.Exists(BackupRoot))
        {
            return null;
        }

        // Skip emptied dirs (already restored): an empty backup is no backup.
        return Directory.GetDirectories(BackupRoot)
            .Where(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Any())
            .OrderByDescending(d => d, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public void RestoreLatestBackup()
    {
        string? dir = LatestBackupDir()
            ?? throw new InvalidOperationException("Резервной копии предыдущей версии нет.");
        RestoreFrom(dir);
    }

    /// <summary>
    /// Moves backed-up files back over the target (loaded files are renamed aside
    /// first), then removes files the update had added. The added-list lives in
    /// the backup dir as .added.txt and is consumed (deleted) by the restore.
    /// </summary>
    public void RestoreFrom(string backupDir)
    {
        if (!Directory.Exists(backupDir))
        {
            throw new InvalidOperationException("Резервная копия не найдена.");
        }

        foreach (string file in Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(backupDir, file);
            if (string.Equals(rel, AddedListFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string target = Path.Combine(_targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            string? trash = null;
            if (File.Exists(target))
            {
                trash = target + ".rollback-trash";
                File.Move(target, trash, overwrite: true);
            }

            File.Move(file, target);
            if (trash is not null)
            {
                try { File.Delete(trash); } catch { /* still loaded; cleaned next launch */ }
            }
        }

        RemoveAddedFiles(backupDir);
    }

    private void RemoveAddedFiles(string backupDir)
    {
        string listPath = Path.Combine(backupDir, AddedListFileName);
        if (!File.Exists(listPath))
        {
            return;
        }

        foreach (string rel in File.ReadAllLines(listPath))
        {
            if (string.IsNullOrWhiteSpace(rel))
            {
                continue;
            }

            string target = Path.Combine(_targetDir, rel.Trim());
            try
            {
                if (File.Exists(target))
                {
                    string trash = target + ".rollback-trash";
                    File.Move(target, trash, overwrite: true);
                    try { File.Delete(trash); } catch { /* still loaded; cleaned next launch */ }
                }
            }
            catch
            {
                // Best effort: an orphaned extra file is harmless, a failed restore is not.
            }
        }

        try { File.Delete(listPath); } catch { /* best effort */ }
    }

    /// <summary>
    /// Runs before the main window is created.
    /// Phase "applying" means the previous process died mid-swap: restore from
    /// backup first. Phase "ready" with attempts=0 is the first run of a new
    /// version: bump the counter and let it run (MarkVerified clears it on
    /// success). "ready" with attempts&gt;=1 means that first run died: restore
    /// and have the caller exit. A failed restore keeps the marker and reports
    /// RestoreFailed (caller exits; the next launch retries the remaining files).
    /// A missing backup dir is unrecoverable-by-design: log loudly, clear the
    /// marker, and run whatever is in the target dir.
    /// </summary>
    public UpdateStartupGuardResult StartupGuard()
    {
        CleanupRollbackTrash();
        try
        {
            if (!TryReadPending(out PendingMarker? marker) || marker is null)
            {
                return UpdateStartupGuardResult.None;
            }

            bool backupUsable = Directory.Exists(marker.BackupDir)
                && Directory.EnumerateFiles(marker.BackupDir, "*", SearchOption.AllDirectories).Any();
            bool applying = string.Equals(marker.Phase, "applying", StringComparison.OrdinalIgnoreCase);

            if (!backupUsable)
            {
                FileLogger.Write($"update {marker.Version}: backup missing at {marker.BackupDir}; clearing pending marker");
                ClearPendingMarker();
                ClearStage();
                return UpdateStartupGuardResult.None;
            }

            if (applying)
            {
                try
                {
                    RestoreFrom(marker.BackupDir);
                }
                catch (Exception ex)
                {
                    FileLogger.Write($"update {marker.Version}: incomplete apply restore failed: {ex.Message}");
                    return UpdateStartupGuardResult.RestoreFailed;
                }

                FileLogger.Write($"update {marker.Version}: incomplete apply rolled back from backup");
                ClearPendingMarker();
                ClearStage();
                return UpdateStartupGuardResult.RestoredAfterCrash;
            }

            if (marker.Attempts >= 1)
            {
                try
                {
                    RestoreFrom(marker.BackupDir);
                }
                catch (Exception ex)
                {
                    FileLogger.Write($"update {marker.Version}: crash-loop restore failed: {ex.Message}");
                    return UpdateStartupGuardResult.RestoreFailed;
                }

                FileLogger.Write($"update {marker.Version} failed its first run; backup restored");
                ClearPendingMarker();
                ClearStage();
                return UpdateStartupGuardResult.RestoredAfterCrash;
            }

            WritePendingMarker(marker with { Attempts = marker.Attempts + 1 });
            FileLogger.Write($"update {marker.Version}: first run (attempt 1)");
            return UpdateStartupGuardResult.PendingFirstRun;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"update startup guard failed: {ex.Message}");
            return UpdateStartupGuardResult.None;
        }
    }

    /// <summary>Called once the main window loaded successfully: the new version is verified.</summary>
    public void MarkVerified()
    {
        if (TryReadPending(out PendingMarker? marker))
        {
            FileLogger.Write($"update {marker!.Version} verified");
            ClearPendingMarker();
        }

        ClearStage();
    }

    private void SwapIntoPlace(string sourceDir, string backupDir)
    {
        var added = new List<string>();
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceDir, file);
            string target = Path.Combine(_targetDir, rel);
            string backup = Path.Combine(backupDir, rel);

            if (File.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Move(target, backup, overwrite: true);
            }
            else
            {
                added.Add(rel);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }

        // Remember which files this update introduced so a rollback can remove them.
        File.WriteAllLines(Path.Combine(backupDir, AddedListFileName), added);
    }

    private void CleanupRollbackTrash()
    {
        try
        {
            if (!Directory.Exists(_targetDir))
            {
                return;
            }

            foreach (string trash in Directory.EnumerateFiles(_targetDir, "*.rollback-trash", SearchOption.AllDirectories))
            {
                try { File.Delete(trash); } catch { /* still loaded */ }
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    private bool TryReadPending(out PendingMarker? marker)
    {
        marker = null;
        try
        {
            if (!File.Exists(PendingMarkerPath))
            {
                return false;
            }

            marker = JsonSerializer.Deserialize<PendingMarker>(File.ReadAllText(PendingMarkerPath));
            return marker is not null;
        }
        catch
        {
            return false;
        }
    }

    private void WritePendingMarker(PendingMarker marker)
    {
        Directory.CreateDirectory(_updatesDir);
        // Atomic: a crash mid-write must not truncate the marker the guard relies on.
        string tmp = PendingMarkerPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(marker));
        File.Move(tmp, PendingMarkerPath, overwrite: true);
    }

    internal void ClearPendingMarker()
    {
        try { File.Delete(PendingMarkerPath); } catch { /* best effort */ }
    }

    private sealed record PendingMarker(string Version, string BackupDir, int Attempts, string Phase);
}
