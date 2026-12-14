using System.IO.Compression;
using System.Text.Json;
using Nexus.Core;
using NexusIsland.Platform;
using Xunit;

namespace Nexus.Tests;

public class UpdateServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-update-" + Guid.NewGuid().ToString("N"));
    private readonly string _updatesDir;
    private readonly string _targetDir;

    public UpdateServiceTests()
    {
        _updatesDir = Path.Combine(_root, "updates");
        _targetDir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(_targetDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Temp cleanup best-effort.
        }
    }

    private string MakeZip(params (string Entry, string Content)[] files)
    {
        string zipPath = Path.Combine(_root, "release.zip");
        using (var stream = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach ((string entry, string content) in files)
            {
                ZipArchiveEntry e = archive.CreateEntry(entry);
                using var writer = new StreamWriter(e.Open());
                writer.Write(content);
            }
        }

        return zipPath;
    }

    [Fact]
    public void StageFromZip_ExtractsFilesIntoStageDir()
    {
        var service = new UpdateService(_updatesDir, _targetDir);
        string zip = MakeZip(("NexusIsland.dll", "new-dll"), ("runtimes/win-x64/native/e_sqlite3.dll", "native"));

        service.StageFromZip(zip);

        Assert.True(service.HasStagedUpdate);
        Assert.Equal("new-dll", File.ReadAllText(Path.Combine(service.StageDir, "NexusIsland.dll")));
        Assert.Equal("native", File.ReadAllText(Path.Combine(service.StageDir, "runtimes", "win-x64", "native", "e_sqlite3.dll")));
    }

    [Fact]
    public void StageFromZip_TraversalEntry_IsRejected()
    {
        var service = new UpdateService(_updatesDir, _targetDir);
        string zip = MakeZip(("../evil.txt", "pwned"));

        Assert.Throws<InvalidOperationException>(() => service.StageFromZip(zip));
        Assert.False(File.Exists(Path.Combine(_root, "evil.txt")));
    }

    [Fact]
    public void ApplyStaged_ThenRestoreLatestBackup_Roundtrips()
    {
        File.WriteAllText(Path.Combine(_targetDir, "app.dll"), "old");
        File.WriteAllText(Path.Combine(_targetDir, "keep.txt"), "keep");
        var service = new UpdateService(_updatesDir, _targetDir);
        service.StageFromZip(MakeZip(("app.dll", "new"), ("extra.dll", "x")));

        service.ApplyStaged("9.9.9");

        Assert.Equal("new", File.ReadAllText(Path.Combine(_targetDir, "app.dll")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(_targetDir, "extra.dll")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(_targetDir, "keep.txt")));
        Assert.True(service.HasBackup);

        service.RestoreLatestBackup();

        Assert.Equal("old", File.ReadAllText(Path.Combine(_targetDir, "app.dll")));
    }

    [Fact]
    public async Task DownloadAndStage_MissingSha256_RejectedBeforeDownload()
    {
        var service = new UpdateService(_updatesDir, _targetDir);
        var manifest = new UpdateManifest("9.9.9", UpdateChannel.Stable, "http://127.0.0.1:1/never.zip", null, null);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DownloadAndStageAsync(manifest));

        Assert.Contains("контрольной суммы", ex.Message);
    }

    [Fact]
    public void StageFromZip_SiblingPrefixEntry_IsRejected()
    {
        var service = new UpdateService(_updatesDir, _targetDir);
        // ".../staged_evil/x" starts with ".../staged" as a string prefix but is outside it.
        string zip = MakeZip(("../staged_evil/x.txt", "pwned"));

        Assert.Throws<InvalidOperationException>(() => service.StageFromZip(zip));
        Assert.False(File.Exists(Path.Combine(_updatesDir, "staged_evil", "x.txt")));
    }

    [Fact]
    public void ApplyStaged_ClearsStage_AndRestoreRemovesAddedFiles()
    {
        File.WriteAllText(Path.Combine(_targetDir, "app.dll"), "old");
        var service = new UpdateService(_updatesDir, _targetDir);
        service.StageFromZip(MakeZip(("app.dll", "new"), ("extra.dll", "x")));

        service.ApplyStaged("9.9.9");

        Assert.False(service.HasStagedUpdate);
        Assert.Equal("new", File.ReadAllText(Path.Combine(_targetDir, "app.dll")));

        service.RestoreLatestBackup();

        Assert.Equal("old", File.ReadAllText(Path.Combine(_targetDir, "app.dll")));
        Assert.False(File.Exists(Path.Combine(_targetDir, "extra.dll")), "Rollback must remove files the update added.");
        Assert.False(service.HasBackup, "Restored (emptied) backup must not be offered again.");
    }

    [Fact]
    public void StartupGuard_FirstRunThenCrash_RestoresBackup()
    {
        File.WriteAllText(Path.Combine(_targetDir, "app.dll"), "old");
        var service = new UpdateService(_updatesDir, _targetDir);
        service.StageFromZip(MakeZip(("app.dll", "new")));
        service.ApplyStaged("9.9.9");
        Assert.Equal("new", File.ReadAllText(Path.Combine(_targetDir, "app.dll")));

        // First launch of the new version: attempts 0 -> 1, allowed to run.
        Assert.Equal(UpdateStartupGuardResult.PendingFirstRun, service.StartupGuard());
        // Second launch with the marker still armed: previous first run died.
        Assert.Equal(UpdateStartupGuardResult.RestoredAfterCrash, service.StartupGuard());
        Assert.Equal("old", File.ReadAllText(Path.Combine(_targetDir, "app.dll")));
        // Marker consumed: subsequent launches are clean.
        Assert.Equal(UpdateStartupGuardResult.None, service.StartupGuard());
    }

    [Fact]
    public void StartupGuard_IncompleteApply_RollsBackTornSwap()
    {
        // Simulate a crash mid-swap: marker phase=applying, one file already
        // moved to backup, target missing it, new file already copied for another.
        string backupDir = Path.Combine(_updatesDir, "backup", "20260101000000000");
        Directory.CreateDirectory(backupDir);
        File.WriteAllText(Path.Combine(backupDir, "app.dll"), "old");
        File.WriteAllText(Path.Combine(_targetDir, "other.dll"), "new-other");
        File.WriteAllText(Path.Combine(backupDir, "other.dll"), "old-other");
        File.WriteAllText(Path.Combine(_updatesDir, "pending.json"),
            "{\"Version\":\"9.9.9\",\"BackupDir\":" + JsonSerializer.Serialize(backupDir) + ",\"Attempts\":0,\"Phase\":\"applying\"}");
        var service = new UpdateService(_updatesDir, _targetDir);

        Assert.Equal(UpdateStartupGuardResult.RestoredAfterCrash, service.StartupGuard());
        Assert.Equal("old", File.ReadAllText(Path.Combine(_targetDir, "app.dll")));
        Assert.Equal("old-other", File.ReadAllText(Path.Combine(_targetDir, "other.dll")));
    }

    [Theory]
    [InlineData(UpdateChannel.Stable, "stable.json")]
    [InlineData(UpdateChannel.Preview, "preview.json")]
    [InlineData(UpdateChannel.Dev, "dev.json")]
    public void ManifestUrl_PointsAtChannelFile(UpdateChannel channel, string file)
    {
        Assert.EndsWith("/updates/" + file, UpdateService.ManifestUrl(channel));
    }
}
