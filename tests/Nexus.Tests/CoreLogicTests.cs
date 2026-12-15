using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class CpuUsageCalculatorTests
{
    [Fact]
    public void FullyIdle_IsZeroPercent()
    {
        // idle advances by the whole kernel+user delta => 0% busy
        double? result = CpuUsageCalculator.Compute(
            prevIdle: 100, prevKernel: 100, prevUser: 100,
            nextIdle: 200, nextKernel: 150, nextUser: 150);
        Assert.Equal(0, result);
    }

    [Fact]
    public void FullyBusy_IsHundredPercent()
    {
        double? result = CpuUsageCalculator.Compute(
            prevIdle: 100, prevKernel: 100, prevUser: 100,
            nextIdle: 100, nextKernel: 150, nextUser: 150);
        Assert.Equal(100, result);
    }

    [Fact]
    public void HalfBusy_IsFiftyPercent()
    {
        double? result = CpuUsageCalculator.Compute(0, 0, 0, 50, 60, 40);
        Assert.Equal(50, result);
    }

    [Fact]
    public void NoDelta_ReturnsNull()
    {
        Assert.Null(CpuUsageCalculator.Compute(10, 10, 10, 10, 10, 10));
    }
}

public class CalculatorAndFormatterTests
{
    [Fact]
    public void MemoryPercent_KnownValues()
    {
        Assert.Equal(75, MemoryUsageCalculator.PercentUsed(1000, 250));
        Assert.Equal(0, MemoryUsageCalculator.PercentUsed(0, 0));
    }

    [Fact]
    public void NetworkThroughput_ConvertsToMegabytesPerSecond()
    {
        double mbps = NetworkThroughputCalculator.MegaBytesPerSecond(0, 1024 * 1024, 1.0);
        Assert.Equal(1.0, mbps, precision: 6);
        Assert.Equal(0, NetworkThroughputCalculator.MegaBytesPerSecond(100, 50, 1.0));
    }

    [Theory]
    [InlineData(512UL, "512 B")]
    [InlineData(1024UL, "1.0 KB")]
    [InlineData(1536UL, "1.5 KB")]
    public void ByteFormatter_Formats(ulong bytes, string expected)
    {
        Assert.Equal(expected, ByteFormatter.Format(bytes));
    }
}

public class LauncherSearchTests
{
    private static readonly LaunchItem[] Items =
    {
        new("vs", "Visual Studio", "devenv.exe"),
        new("code", "Visual Studio Code", "code.exe"),
        new("calc", "Calculator", "calc.exe"),
        new("term", "Windows Terminal", "wt.exe"),
    };

    [Fact]
    public void PrefixMatch_BeatsSubstring()
    {
        var results = LauncherSearch.Search("visual", Items, pinnedIds: null);
        Assert.Equal("vs", results.First().Id);
    }

    [Fact]
    public void Acronym_Matches()
    {
        var results = LauncherSearch.Search("vs", Items, pinnedIds: null);
        Assert.Contains(results, i => i.Id == "vs");
    }

    [Fact]
    public void Pinned_SortsAboveUnpinned()
    {
        var results = LauncherSearch.Search("visual", Items, pinnedIds: new[] { "code" });
        Assert.Equal("code", results.First().Id);
    }

    [Fact]
    public void NoMatch_ReturnsEmpty()
    {
        Assert.Empty(LauncherSearch.Search("zzzqqq", Items, pinnedIds: null));
    }
}

public class ClipboardHistoryTests
{
    [Fact]
    public void DuplicateText_MovesToTopWithoutDuplicating()
    {
        var history = new ClipboardHistory();
        history.Add("first");
        history.Add("second");
        Assert.Equal(ClipboardAddResult.Moved, history.Add("first"));
        Assert.Equal(2, history.Entries.Count);
        Assert.Equal("first", history.Entries[0].Text);
    }

    [Fact]
    public void ClearUnpinned_KeepsOnlyPinnedSurvivors()
    {
        // CLIP-11: the clear-all button drops unpinned entries; pinned ones
        // (text AND image) must survive untouched, order intact.
        var history = new ClipboardHistory();
        history.Add("unpinned-old");
        history.Add("pinned-text");
        history.TogglePin(history.Entries[0].Id);
        history.Add("unpinned-new");
        history.AddImage(new byte[] { 1, 2, 3 }, "png-hash-1");
        history.TogglePin(history.Entries[0].Id); // pin the image (newest)
        history.Add("unpinned-top");

        history.ClearUnpinned();

        Assert.Equal(2, history.Entries.Count);
        Assert.All(history.Entries, e => Assert.True(e.IsPinned));
        Assert.Contains(history.Entries, e => e.Text == "pinned-text");
        Assert.Contains(history.Entries, e => e.Kind == ClipboardEntryKind.Image);
        Assert.DoesNotContain(history.Entries, e => e.Text == "unpinned-top");
    }

    [Fact]
    public void ClearUnpinned_OnEmptyOrAllPinned_IsNoOp()
    {
        var history = new ClipboardHistory();
        history.ClearUnpinned(); // must not throw on empty
        Assert.Empty(history.Entries);

        history.Add("only");
        history.TogglePin(history.Entries[0].Id);
        history.ClearUnpinned();
        Assert.Single(history.Entries);
    }

    [Fact]
    public void DisplayOrder_PinnedFirst_NewestWithinGroups()
    {
        var history = new ClipboardHistory();
        history.Add("old-pinned");
        history.TogglePin(history.Entries[0].Id);
        history.Add("middle");
        history.Add("newest-pinned");
        history.TogglePin(history.Entries[0].Id);
        history.Add("brand-new");

        var display = history.DisplayOrder.Select(e => e.Text).ToArray();
        Assert.Equal(new[] { "newest-pinned", "old-pinned", "brand-new", "middle" }, display);
    }

    [Fact]
    public void DisplayOrder_DoesNotMutateStorageOrder()
    {
        var history = new ClipboardHistory();
        history.Add("a");
        history.TogglePin(history.Entries[0].Id);
        history.Add("b");

        _ = history.DisplayOrder;
        // Storage order (Entries) stays newest-first regardless of pins.
        Assert.Equal(new[] { "b", "a" }, history.Entries.Select(e => e.Text).ToArray());
    }

    [Fact]
    public void Filter_KeepsPinnedFirstWithinMatches()
    {
        var history = new ClipboardHistory();
        history.Add("cat older");
        history.Add("cat pinned");
        history.TogglePin(history.Entries[0].Id);
        history.Add("cat newest");

        var filtered = history.Filter("cat").Select(e => e.Text).ToArray();
        Assert.Equal(new[] { "cat pinned", "cat newest", "cat older" }, filtered);
    }

    // CLIP-5: search must reach pinned entries as ordinary matches — a
    // pinned-only hit returns the pinned entry (case-insensitively), and a
    // pinned entry that does not match the query is excluded like any other.
    [Fact]
    public void Filter_PinnedOnlyMatch_ReturnsPinnedEntry()
    {
        var history = new ClipboardHistory();
        history.Add("pinned needle");
        history.TogglePin(history.Entries[0].Id);
        history.Add("fresh hay");
        history.Add("another hay");

        var hit = Assert.Single(history.Filter("NEEDLE"));
        Assert.Equal("pinned needle", hit.Text);
        Assert.True(hit.IsPinned);
    }

    [Fact]
    public void Filter_ExcludesNonMatchingPinned()
    {
        var history = new ClipboardHistory();
        history.Add("pinned haystack");
        history.TogglePin(history.Entries[0].Id);
        history.Add("fresh needle");

        // Precondition: TogglePin no-ops silently on unknown ids — guard
        // against this test quietly degrading into a plain filter test.
        Assert.True(history.Entries.Single(e => e.Text == "pinned haystack").IsPinned);

        var hit = Assert.Single(history.Filter("needle"));
        Assert.Equal("fresh needle", hit.Text);
        Assert.False(hit.IsPinned);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Filter_BlankQuery_ReturnsDisplayOrderPinnedFirst(string? query)
    {
        var history = new ClipboardHistory();
        history.Add("pinned");
        history.TogglePin(history.Entries[0].Id);
        history.Add("fresh");

        Assert.Equal(new[] { "pinned", "fresh" }, history.Filter(query).Select(e => e.Text).ToArray());
    }

    [Fact]
    public void Cap_KeepsNewestUnpinnedAndAllPinned()
    {
        var history = new ClipboardHistory();
        history.Add("pinned");
        history.TogglePin(history.Entries[0].Id);
        for (int i = 0; i < ClipboardHistory.MaxUnpinnedEntries + 20; i++)
        {
            history.Add($"entry-{i}");
        }

        Assert.Equal(ClipboardHistory.MaxUnpinnedEntries + 1, history.Entries.Count);
        Assert.Contains(history.Entries, e => e.Text == "pinned" && e.IsPinned);
    }

    [Fact]
    public void Prune_RemovesStaleUnpinnedOnly()
    {
        var history = new ClipboardHistory();
        history.Restore(new[]
        {
            new ClipboardEntry { Text = "old", CapturedAt = DateTimeOffset.Now.AddDays(-40) },
            new ClipboardEntry { Text = "old-pinned", IsPinned = true, CapturedAt = DateTimeOffset.Now.AddDays(-40) },
            new ClipboardEntry { Text = "fresh", CapturedAt = DateTimeOffset.Now },
        });

        Assert.Equal(1, history.PruneOlderThan(DateTimeOffset.Now, retentionDays: 30));
        Assert.DoesNotContain(history.Entries, e => e.Text == "old");
        Assert.Contains(history.Entries, e => e.Text == "old-pinned");
    }

    [Fact]
    public void OversizedOrEmptyText_IsIgnored()
    {
        var history = new ClipboardHistory();
        Assert.Equal(ClipboardAddResult.Rejected, history.Add(""));
        Assert.Equal(ClipboardAddResult.Rejected, history.Add(new string('x', ClipboardHistory.MaxTextLength + 1)));
        Assert.Empty(history.Entries);
    }

    [Fact]
    public void Image_DedupByHashAndCapKeepsNewest()
    {
        var history = new ClipboardHistory();
        Assert.Equal(ClipboardAddResult.Added, history.AddImage(new byte[] { 1, 2, 3 }, "hash-a"));
        Assert.Equal(ClipboardAddResult.Moved, history.AddImage(new byte[] { 9, 9 }, "hash-a"));
        Assert.Single(history.Entries);

        for (int i = 0; i < ClipboardHistory.MaxUnpinnedImages + 5; i++)
        {
            // Note: byte[] length-1 payloads are fine for Core logic (PNG validity is the shell's job).
            history.AddImage(new byte[] { (byte)i }, $"hash-{i}");
        }

        var images = history.Entries.Where(e => e.Kind == ClipboardEntryKind.Image).ToList();
        Assert.Equal(ClipboardHistory.MaxUnpinnedImages, images.Count);
        Assert.Contains(images, e => e.ContentHash == "hash-a" || e.ContentHash == $"hash-{ClipboardHistory.MaxUnpinnedImages + 4}");
    }

    [Fact]
    public void Image_InvalidPayloadsRejectedAndRestoreFilters()
    {
        var history = new ClipboardHistory();
        Assert.Equal(ClipboardAddResult.Rejected, history.AddImage(null, "h"));
        Assert.Equal(ClipboardAddResult.Rejected, history.AddImage(Array.Empty<byte>(), "h"));
        Assert.Equal(ClipboardAddResult.Rejected, history.AddImage(new byte[] { 1 }, null));
        Assert.Equal(ClipboardAddResult.Rejected, history.AddImage(new byte[ClipboardHistory.MaxImageBytes + 1], "big"));

        history.Restore(new[]
        {
            new ClipboardEntry { Kind = ClipboardEntryKind.Image, ImagePng = null, ContentHash = "x" },
            new ClipboardEntry { Kind = ClipboardEntryKind.Image, ImagePng = new byte[] { 1 }, ContentHash = "ok" },
            new ClipboardEntry { Text = "text-entry" },
        });

        Assert.Equal(2, history.Entries.Count);
        Assert.Contains(history.Entries, e => e.Kind == ClipboardEntryKind.Image && e.ContentHash == "ok");
        Assert.Contains(history.Entries, e => e.Text == "text-entry");
    }

    [Fact]
    public void Filter_MatchesTextCaseInsensitivelyAndKeepsOrder()
    {
        var history = new ClipboardHistory();
        history.Add("Hello World");
        history.Add("unrelated note");
        history.AddImage(new byte[] { 1 }, "img");

        // Newest first: image, unrelated, Hello World.
        var hits = history.Filter("hello");
        var hit = Assert.Single(hits);
        Assert.Equal("Hello World", hit.Text);

        Assert.Equal(3, history.Filter(null).Count);
        Assert.Equal(3, history.Filter("  ").Count);
        Assert.Empty(history.Filter("zzz-no-match"));
        Assert.Equal(3, history.Entries.Count); // filtering never mutates history
    }

    [Fact]
    public void Filter_ImageEntriesMatchImageLabelOnly()
    {
        var history = new ClipboardHistory();
        history.Add("some image of a cat"); // text mentioning the label
        history.AddImage(new byte[] { 1 }, "img");

        var hits = history.Filter("image");
        Assert.Equal(2, hits.Count); // the text entry + the image entry

        var rus = history.Filter("изображ");
        var only = Assert.Single(rus);
        Assert.Equal(ClipboardEntryKind.Image, only.Kind);

        // Live-typing prefixes match from the first characters (review fix).
        var rusPrefix = Assert.Single(history.Filter("изоб"));
        Assert.Equal(ClipboardEntryKind.Image, rusPrefix.Kind);
        Assert.Equal(2, history.Filter("ima").Count); // text hit + image label prefix
        Assert.Contains(history.Filter("my image cat"), e => e.Kind == ClipboardEntryKind.Image);
    }
}

public class SettingsTests
{
    [Fact]
    public void Sanitized_ClampsOutOfRangeValues()
    {
        var settings = new IslandSettings { Opacity = 5, Scale = 0.1, TopOffset = -10, MonitorIndex = -3 }
            .Sanitized();
        Assert.Equal(1.0, settings.Opacity);
        Assert.Equal(0.85, settings.Scale);
        Assert.Equal(0, settings.TopOffset);
        Assert.Equal(0, settings.MonitorIndex);
    }

    // WRK-3: lifetime pomodoro counters survive sanitize within sane caps;
    // corrupt/hand-edited values clamp instead of leaking through.
    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(7, 7)]
    [InlineData(int.MaxValue, PomodoroStats.MaxSessions)]
    public void Sanitized_ClampsPomodoroTotalWorkSessions(int input, int expected)
    {
        var settings = new IslandSettings { PomodoroTotalWorkSessions = input }.Sanitized();
        Assert.Equal(expected, settings.PomodoroTotalWorkSessions);
    }

    [Theory]
    [InlineData(-100, 0)]
    [InlineData(0, 0)]
    [InlineData(125, 125)]
    [InlineData(int.MaxValue, PomodoroStats.MaxFocusMinutes)]
    public void Sanitized_ClampsPomodoroTotalFocusMinutes(int input, int expected)
    {
        var settings = new IslandSettings { PomodoroTotalFocusMinutes = input }.Sanitized();
        Assert.Equal(expected, settings.PomodoroTotalFocusMinutes);
    }

    // UPD-2: last-check stamp clamps to [0, 2100-01-01]; the toggle copies through.
    [Theory]
    [InlineData(-5L, 0L)]
    [InlineData(0L, 0L)]
    [InlineData(1730000000L, 1730000000L)]
    [InlineData(long.MaxValue, 4102444800L)]
    public void Sanitized_ClampsLastUpdateCheck(long input, long expected)
    {
        var settings = new IslandSettings { LastUpdateCheckUnixSeconds = input, AutoCheckUpdates = false }.Sanitized();
        Assert.Equal(expected, settings.LastUpdateCheckUnixSeconds);
        Assert.False(settings.AutoCheckUpdates);
    }

    [Fact]
    public void FreshSettings_AutoCheckUpdatesOnAndNeverChecked()
    {
        // Pin the first-install default (UPD-2 review): silent announce-only
        // checks are ON, and no check has happened yet (due immediately).
        var settings = new IslandSettings();
        Assert.True(settings.AutoCheckUpdates);
        Assert.Equal(0, settings.LastUpdateCheckUnixSeconds);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(10, 10)]
    [InlineData(9999, 480)]
    public void Sanitized_ClampsGamingSessionSummaryMinutes(int input, int expected)
    {
        var clamped = new IslandSettings { GamingSessionSummaryMinutes = input }.Sanitized();
        Assert.Equal(expected, clamped.GamingSessionSummaryMinutes);
    }

    [Fact]
    public void Sanitized_ClampsPomodoroMinutes()
    {
        var clamped = new IslandSettings
        {
            PomodoroWorkMinutes = 0,
            PomodoroShortBreakMinutes = -5,
            PomodoroLongBreakMinutes = 10_000,
        }.Sanitized();
        Assert.Equal(1, clamped.PomodoroWorkMinutes);
        Assert.Equal(1, clamped.PomodoroShortBreakMinutes);
        Assert.Equal(240, clamped.PomodoroLongBreakMinutes);
    }

    [Fact]
    public void Sanitized_ClampsDndScheduleMinutesAndKeepsFlag()
    {
        var clamped = new IslandSettings
        {
            DndScheduleEnabled = true,
            DndStartMinutes = -10,
            DndEndMinutes = 99_999,
        }.Sanitized();
        Assert.True(clamped.DndScheduleEnabled);
        Assert.Equal(0, clamped.DndStartMinutes);
        Assert.Equal(DndSchedule.MinutesPerDay - 1, clamped.DndEndMinutes);

        var defaults = new IslandSettings().Sanitized();
        Assert.False(defaults.DndScheduleEnabled);
        Assert.Equal(DndSchedule.DefaultStartMinutes, defaults.DndStartMinutes);
        Assert.Equal(DndSchedule.DefaultEndMinutes, defaults.DndEndMinutes);
    }

    [Fact]
    public void Sanitized_PomodoroDefaultsPreserved()
    {
        var defaults = new IslandSettings().Sanitized();
        Assert.Equal(25, defaults.PomodoroWorkMinutes);
        Assert.Equal(5, defaults.PomodoroShortBreakMinutes);
        Assert.Equal(15, defaults.PomodoroLongBreakMinutes);
    }
}

public class ModuleRegistryTests
{
    private sealed class OkModule : IIslandModule
    {
        public ModuleManifest Manifest { get; } = new("ok", "OK", "1.0", "", Array.Empty<string>(), Array.Empty<string>());
        public void Initialize(IServiceProvider services) { }
        public void Shutdown() { }
    }

    private sealed class ThrowingModule : IIslandModule
    {
        public ModuleManifest Manifest { get; } = new("bad", "Bad", "1.0", "", Array.Empty<string>(), Array.Empty<string>());
        public void Initialize(IServiceProvider services) => throw new InvalidOperationException("boom");
        public void Shutdown() { }
    }

    [Fact]
    public void ThrowingModule_IsIsolatedAsFailed()
    {
        var registry = new ModuleRegistry();
        Assert.True(registry.Register(new OkModule()));
        Assert.False(registry.Register(new ThrowingModule()));

        Assert.Equal(ModuleStatus.Running, registry.Modules.Single(m => m.Manifest.Id == "ok").Status);
        var bad = registry.Modules.Single(m => m.Manifest.Id == "bad");
        Assert.Equal(ModuleStatus.Failed, bad.Status);
        Assert.Contains("boom", bad.LastError);
    }

    [Fact]
    public void DuplicateRegistration_IsIgnored()
    {
        var registry = new ModuleRegistry();
        Assert.True(registry.Register(new OkModule()));
        Assert.False(registry.Register(new OkModule()));
        Assert.Single(registry.Modules);
    }
}
