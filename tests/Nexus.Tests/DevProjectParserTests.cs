using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class DevProjectParserTests
{
    private const string StateMd = """
        # Состояние проекта

        ## Последняя завершённая задача

        - Итерация 6: CLIP-2 — изображения в буфере.

        ## Текущая задача

        - Итерация 7: MOD-1.

        ## Ближайшие приоритеты

        1. MOD-2
        2. AI-1

        ## Известные проблемы

        - См. KNOWN_ISSUES.md. Главное — хоткеи.
        """;

    [Fact]
    public void ParseState_ExtractsSections()
    {
        var state = DevProjectParser.ParseState(StateMd);
        Assert.Contains("Итерация 6", state.LastCompletedTask);
        Assert.Contains("Итерация 7", state.CurrentTask);
        Assert.Contains(state.Priorities, p => p.Contains("MOD-2"));
        Assert.Contains(state.KnownProblems, p => p.Contains("хоткеи"));
    }

    [Fact]
    public void ParseState_EmptyInputIsEmptyNotFabricated()
    {
        var state = DevProjectParser.ParseState(null);
        Assert.Null(state.LastCompletedTask);
        Assert.Empty(state.Priorities);
    }

    private const string BacklogMd = """
        # Бэклог

        - **CORE-1 DONE** — готово.
        - **UI-1 P0** — DONE (итерация 2): confirma.
        - **DB-1 P1** — SQLite вместо JSON.
        - просто буллет без id
        - **SET-1 P1** — выбор монитора в UI.
        """;

    [Fact]
    public void ParseBacklog_SplitsOpenAndDone()
    {
        var info = DevProjectParser.ParseBacklog(BacklogMd);
        Assert.Equal(2, info.OpenItems.Count);
        Assert.Contains(info.OpenItems, i => i.Id == "DB-1");
        Assert.Contains(info.OpenItems, i => i.Id == "SET-1");
        Assert.Equal(2, info.DoneItems.Count);
        Assert.Contains(info.DoneItems, i => i.Id == "CORE-1");
        Assert.Contains(info.DoneItems, i => i.Id == "UI-1");
    }

    [Fact]
    public void ParseGitLog_TabSeparatedLines()
    {
        string log = "abc1234\tfeat: thing one\t2 hours ago\ndef5678\tfix: thing two\tyesterday\n\nbadline-without-tabs\n";
        var commits = DevProjectParser.ParseGitLog(log);
        Assert.Equal(2, commits.Count);
        Assert.Equal("abc1234", commits[0].Hash);
        Assert.Equal("feat: thing one", commits[0].Subject);
        Assert.Equal("2 hours ago", commits[0].RelativeDate);
    }

    [Fact]
    public void ParseGitLog_TimestampFormat_ParsesCommittedAt()
    {
        // DEV-6: %h\t%s\t%ct\t%cr — unix stamp in field 3, %cr fallback in field 4.
        long stamp = new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.FromHours(3)).ToUnixTimeSeconds();
        string log = $"abc1234\tfeat: timed\t{stamp}\t2 hours ago\n";
        var commits = DevProjectParser.ParseGitLog(log);

        var commit = Assert.Single(commits);
        Assert.Equal("abc1234", commit.Hash);
        Assert.Equal("feat: timed", commit.Subject);
        Assert.Equal("2 hours ago", commit.RelativeDate);
        Assert.NotNull(commit.CommittedAt);
        Assert.Equal(stamp, commit.CommittedAt!.Value.ToUnixTimeSeconds());
        // Local frame (UPD-3 lesson): RelativeTime compares .Date per-operand,
        // and callers pass DateTimeOffset.Now — the stamp must be local too.
        // Expected offset is taken AT THE STAMP INSTANT (DST-safe), not "now".
        var expectedOffset = TimeZoneInfo.ConvertTime(
            DateTimeOffset.FromUnixTimeSeconds(stamp), TimeZoneInfo.Local).Offset;
        Assert.Equal(expectedOffset, commit.CommittedAt!.Value.Offset);
    }

    [Theory]
    [InlineData("not-a-number")]
    [InlineData("-5")]
    [InlineData("99999999999999999999")]
    [InlineData("")]
    public void ParseGitLog_BadStamp_FallsBackToRelativeDate(string third)
    {
        string log = $"abc1234\tsubject\t{third}\n";
        var commit = Assert.Single(DevProjectParser.ParseGitLog(log));
        Assert.Null(commit.CommittedAt);
        Assert.Equal(third, commit.RelativeDate);
    }

    [Fact]
    public void ParseGitLog_FourFieldBadStamp_KeepsRealFallback()
    {
        // Review catch: a garbage %ct in a 4-field line must NOT displace
        // the real %cr fallback sitting in field[3].
        string log = "abc1234\tsubject\tnot-a-number\t2 hours ago\n";
        var commit = Assert.Single(DevProjectParser.ParseGitLog(log));
        Assert.Null(commit.CommittedAt);
        Assert.Equal("2 hours ago", commit.RelativeDate);
    }

    [Fact]
    public void ParseGitLog_RespectsMax()
    {
        string log = string.Join("\n", Enumerable.Range(0, 20).Select(i => $"h{i}\tsubject {i}\t{i} days ago"));
        Assert.Equal(5, DevProjectParser.ParseGitLog(log, max: 5).Count);
    }

    [Theory]
    [InlineData("main\n", "main")]
    [InlineData("  feature/x-1  \r\n", "feature/x-1")]
    [InlineData("main\nextra line", "main")]
    public void ParseBranch_ValidNames(string? output, string expected)
    {
        Assert.Equal(expected, DevProjectParser.ParseBranch(output));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two words")]
    [InlineData("has\ttab")]
    public void ParseBranch_Garbage_ReturnsNull(string? output)
    {
        Assert.Null(DevProjectParser.ParseBranch(output));
    }

    [Fact]
    public void ParseBranch_DetachedHead_LiteralByDefaultNullableWithFlag()
    {
        Assert.Equal("HEAD", DevProjectParser.ParseBranch("HEAD\n"));
        Assert.Null(DevProjectParser.ParseBranch("HEAD\n", detachedHeadIsBranch: false));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("   \n\n", 0)]
    [InlineData(" M src/a.cs\n", 1)]
    [InlineData(" M src/a.cs\r\n?? artifacts/x.png\r\nM  staged.cs\n", 3)]
    [InlineData("?? one\n?? two\n?? three\n?? four\n", 4)]
    public void CountDirtyEntries_CountsNonBlankLines(string? output, int expected)
    {
        Assert.Equal(expected, DevProjectParser.CountDirtyEntries(output));
    }

    [Theory]
    [InlineData("## main...origin/main", null, null)]
    [InlineData("## main...origin/main [ahead 1]", 1, null)]
    [InlineData("## main...origin/main [behind 2]", null, 2)]
    [InlineData("## main...origin/main [ahead 3, behind 2]", 3, 2)]
    [InlineData("## main...origin/main [ahead 12, behind 345]", 12, 345)]
    [InlineData("## main...origin/ahead [ahead 1]", 1, null)]
    [InlineData("## main...origin/behind [behind 2]", null, 2)]
    [InlineData("## main", null, null)]
    [InlineData("## No commits yet on main", null, null)]
    [InlineData("## HEAD (no branch)", null, null)]
    [InlineData("## main...origin/main [gone]", null, null)]
    [InlineData(" M src/a.cs", null, null)]
    [InlineData("", null, null)]
    [InlineData(null, null, null)]
    public void ParseSyncOffset_ReadsCountsOrNull(string? output, int? expectedAhead, int? expectedBehind)
    {
        var (ahead, behind) = DevProjectParser.ParseSyncOffset(output);
        Assert.Equal(expectedAhead, ahead);
        Assert.Equal(expectedBehind, behind);
    }

    [Fact]
    public void ParseSyncOffset_HeaderFollowedByEntries_ReadsHeaderOnly()
    {
        var (ahead, behind) = DevProjectParser.ParseSyncOffset(
            "## main...origin/main [ahead 2, behind 1]\n M src/a.cs\n");
        Assert.Equal(2, ahead);
        Assert.Equal(1, behind);
    }
}

/// <summary>DEV-9: Home-page one-liner — only real snapshot facts, "" hides.</summary>
public class DevSummaryFormatterTests
{
    [Fact]
    public void FullFacts_AllPartsShown()
    {
        Assert.Equal("Репозиторий: ветка: main · изменений: 3 · открыто задач: 5",
            DevSummaryFormatter.Format("main", dirtyCount: 3, openBacklogCount: 5));
    }

    [Fact]
    public void CleanTree_SaysClean()
    {
        Assert.Equal("Репозиторий: ветка: master · чисто",
            DevSummaryFormatter.Format("master", dirtyCount: 0, openBacklogCount: 0));
    }

    [Fact]
    public void UnknownDirty_OmittedNeverClaimedClean()
    {
        Assert.Equal("Репозиторий: ветка: main · открыто задач: 2",
            DevSummaryFormatter.Format("main", dirtyCount: -1, openBacklogCount: 2));
        Assert.DoesNotContain("чисто", DevSummaryFormatter.Format("main", -1, 2));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingBranch_WithOtherFacts_ShowsDash(string? branch)
    {
        Assert.Equal("Репозиторий: ветка: — · чисто",
            DevSummaryFormatter.Format(branch, dirtyCount: 0, openBacklogCount: 0));
    }

    [Theory]
    [InlineData(null, -1, 0)]
    [InlineData("", -1, 0)]
    [InlineData("  ", -1, -3)]
    public void NoFactsAtAll_HidesLine(string? branch, int dirtyCount, int openCount)
    {
        Assert.Equal(string.Empty, DevSummaryFormatter.Format(branch, dirtyCount, openCount));
    }

    [Fact]
    public void Branch_IsTrimmed()
    {
        Assert.Equal("Репозиторий: ветка: dev · чисто",
            DevSummaryFormatter.Format("  dev  ", dirtyCount: 0, openBacklogCount: 0));
    }

    [Fact]
    public void Branch_ControlChars_BecomeSpacesOneLine()
    {
        // Review hardening: Format is public Core API — a newline must never
        // break the one-line contract.
        string line = DevSummaryFormatter.Format("fea\nture", dirtyCount: 0, openBacklogCount: 0);
        Assert.Equal("Репозиторий: ветка: fea ture · чисто", line);
        Assert.DoesNotContain('\n', line);
    }

    [Fact]
    public void OtherNegatives_AreUnknownNotClean()
    {
        Assert.Equal("Репозиторий: ветка: main", DevSummaryFormatter.Format("main", dirtyCount: -2, openBacklogCount: -1));
    }
}
