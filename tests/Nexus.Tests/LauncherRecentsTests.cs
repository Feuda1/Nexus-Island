using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class LauncherRecentsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static long DaysAgo(double days) => Now.AddDays(-days).ToUnixTimeSeconds();

    private static readonly LaunchItem[] Items =
    {
        new("alpha", "Alpha", "alpha.exe"),
        new("beta", "Beta", "beta.exe"),
        new("gamma", "Gamma", "gamma.exe"),
        new("delta", "Delta", "delta.exe"),
    };

    [Fact]
    public void Record_NewApp_AddsWithCountOneAndStamp()
    {
        var recents = LauncherRecents.Record(null, "alpha", Now);

        var entry = Assert.Single(recents);
        Assert.Equal("alpha", entry.Id);
        Assert.Equal(1, entry.LaunchCount);
        Assert.Equal(Now.ToUnixTimeSeconds(), entry.LastLaunchedUnixSeconds);
    }

    [Fact]
    public void Record_ExistingApp_IncrementsAndRestamps()
    {
        var first = LauncherRecents.Record(null, "alpha", Now.AddDays(-2));
        var second = LauncherRecents.Record(first, "alpha", Now);

        var entry = Assert.Single(second);
        Assert.Equal(2, entry.LaunchCount);
        Assert.Equal(Now.ToUnixTimeSeconds(), entry.LastLaunchedUnixSeconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Record_BlankId_ReturnsSanitizedCurrent(string? id)
    {
        var current = LauncherRecents.Record(null, "alpha", Now);
        var result = LauncherRecents.Record(current, id!, Now);

        Assert.Equal(current, result);
    }

    [Fact]
    public void Record_CapsAtMaxTrackedKeepingFreshestScores()
    {
        IReadOnlyList<LauncherRecent> recents = Array.Empty<LauncherRecent>();
        for (int i = 0; i < LauncherRecents.MaxTracked + 5; i++)
        {
            recents = LauncherRecents.Record(recents, $"app-{i}", Now);
        }

        Assert.Equal(LauncherRecents.MaxTracked, recents.Count);
        // An already-tracked app re-launched reaches count 2 and survives.
        recents = LauncherRecents.Record(recents, "app-0", Now);
        Assert.Contains(recents, r => r.Id == "app-0");
        Assert.Equal(LauncherRecents.MaxTracked, recents.Count);
    }

    [Fact]
    public void Record_NewAppAgainstHotIncumbents_SurvivesCapByExemption()
    {
        // Review scenario: 8 incumbents at count 100 (score ~1000 each);
        // a first-ever launch scores 10 and must not evict itself.
        var incumbents = Enumerable.Range(0, LauncherRecents.MaxTracked)
            .Select(i => new LauncherRecent($"hot-{i}", 100, DaysAgo(0)))
            .ToArray();

        var after = LauncherRecents.Record(incumbents, "newbie", Now);

        Assert.Equal(LauncherRecents.MaxTracked, after.Count);
        var fresh = Assert.Single(after, r => r.Id == "newbie");
        Assert.Equal(1, fresh.LaunchCount);
        Assert.Equal("newbie", after[^1].Id); // displaced the weakest survivor
    }

    [Fact]
    public void Rank_TieBreaks_ByStampThenId()
    {
        var recents = new[]
        {
            new LauncherRecent("b-id", 5, DaysAgo(2)),
            new LauncherRecent("a-id", 5, DaysAgo(2)),
            new LauncherRecent("c-id", 5, DaysAgo(1)),
        };

        var ranked = LauncherRecents.Rank(recents, Now).Select(r => r.Id).ToArray();

        // c-id fresher (higher score); a/b equal score+stamp → id ascending.
        Assert.Equal(new[] { "c-id", "a-id", "b-id" }, ranked);
    }

    [Fact]
    public void Score_HalfLifeDecay_ExactValues()
    {
        Assert.Equal(40.0, LauncherRecents.Score(new LauncherRecent("x", 4, DaysAgo(0)), Now));
        Assert.Equal(20.0, LauncherRecents.Score(new LauncherRecent("x", 4, DaysAgo(14)), Now));
        Assert.Equal(10.0, LauncherRecents.Score(new LauncherRecent("x", 4, DaysAgo(28)), Now));
    }

    [Fact]
    public void Sanitize_EqualCountDedup_KeepsNewerStamp()
    {
        var dirty = new[]
        {
            new LauncherRecent("dup", 5, 100),
            new LauncherRecent("dup", 5, 200),
        };

        var clean = Assert.Single(LauncherRecents.Sanitize(dirty));
        Assert.Equal(200, clean.LastLaunchedUnixSeconds);
    }

    [Fact]
    public void Rank_FrequentBeatsFresh_ButStaleSinks()
    {
        var recents = new[]
        {
            new LauncherRecent("fresh-once", 1, DaysAgo(0)),
            new LauncherRecent("frequent", 6, DaysAgo(1)),
            new LauncherRecent("stale-favorite", 6, DaysAgo(60)),
        };

        var ranked = LauncherRecents.Rank(recents, Now).Select(r => r.Id).ToArray();
        Assert.Equal(new[] { "frequent", "fresh-once", "stale-favorite" }, ranked);
    }

    [Fact]
    public void Score_FutureStamp_TreatedAsJustLaunched()
    {
        var recent = new LauncherRecent("skewed", 2, Now.AddDays(3).ToUnixTimeSeconds());
        Assert.Equal(20.0, LauncherRecents.Score(recent, Now));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 5)]
    [InlineData(10, 50)]
    [InlineData(999, 50)]
    public void SearchBonus_CapsAt50(int count, int expected)
    {
        Assert.Equal(expected, LauncherRecents.SearchBonus(new LauncherRecent("x", count, 0)));
        Assert.Equal(0, LauncherRecents.SearchBonus(null));
    }

    [Fact]
    public void Sanitize_DedupsClampsAndDropsBlanks()
    {
        var dirty = new[]
        {
            new LauncherRecent("dup", 1, 100),
            new LauncherRecent("dup", 5, 50), // stronger: higher count wins
            new LauncherRecent("neg", -3, -10),
            new LauncherRecent("  ", 9, 9),
            null!,
        };

        var clean = LauncherRecents.Sanitize(dirty);

        // Count-0/negative entries are dropped entirely (review fix).
        Assert.Single(clean);
        var dup = clean.Single(r => r.Id == "dup");
        Assert.Equal(5, dup.LaunchCount);
    }

    [Fact]
    public void Sanitize_NullOrEmpty_IsEmpty()
    {
        Assert.Empty(LauncherRecents.Sanitize(null));
        Assert.Empty(LauncherRecents.Sanitize(Array.Empty<LauncherRecent>()));
    }

    [Fact]
    public void Search_EmptyQuery_PinnedThenRecentsThenRestByName()
    {
        var recents = new[]
        {
            new LauncherRecent("gamma", 3, DaysAgo(0)),
            new LauncherRecent("alpha", 1, DaysAgo(0)),
        };

        var results = LauncherSearch.Search("", Items, new[] { "beta" }, recents, Now, maxResults: 8);

        Assert.Equal(new[] { "beta", "gamma", "alpha", "delta" }, results.Select(i => i.Id).ToArray());
    }

    [Fact]
    public void Search_EmptyQuery_NoRecents_PinnedThenAlphabetical()
    {
        var results = LauncherSearch.Search("  ", Items, new[] { "gamma" }, null, Now);

        Assert.Equal(new[] { "gamma", "alpha", "beta", "delta" }, results.Select(i => i.Id).ToArray());
    }

    [Fact]
    public void Search_Query_RecencyBonusBreaksTiesButNeverResurrectsNonMatch()
    {
        var recents = new[] { new LauncherRecent("beta", 50, DaysAgo(0)) };

        // "a" matches Alpha/Gamma/Delta textually; Beta does not contain "a"…
        // (it does end with "a" — use "alp" instead for a clean case.)
        var results = LauncherSearch.Search("alp", Items, Array.Empty<string>(), recents, Now);

        Assert.Equal(new[] { "alpha" }, results.Select(i => i.Id).ToArray());
    }

    [Fact]
    public void Search_Query_FrequentMatchWinsTie()
    {
        // "a" prefix-matches Alpha (1000-len); Gamma/Delta contain it.
        // Both Gamma and Delta score by containment; the frequent one wins.
        var recents = new[] { new LauncherRecent("delta", 10, DaysAgo(0)) };

        var results = LauncherSearch.Search("a", Items, Array.Empty<string>(), recents, Now);

        Assert.Equal("delta", results[1].Id); // after Alpha (prefix class)
    }

    [Fact]
    public void Search_EmptyQuery_PinnedPhaseIsCappedAtMaxResults()
    {
        var many = Enumerable.Range(0, 12)
            .Select(i => new LaunchItem($"app-{i}", $"App {i}", $"app{i}.exe"))
            .ToArray();
        var pinned = many.Select(i => i.Id).ToArray();

        var results = LauncherSearch.Search("", many, pinned, null, Now, maxResults: 4);

        Assert.Equal(4, results.Count);
    }

    [Fact]
    public void Search_EmptyQuery_MissingPinnedIdsAreSkipped()
    {
        var results = LauncherSearch.Search("", Items, new[] { "ghost", "beta" }, null, Now);

        Assert.Equal("beta", results[0].Id);
        Assert.DoesNotContain(results, i => i.Id == "ghost");
    }

    [Fact]
    public void Search_WithoutRecents_MatchesClassicRanking()
    {
        var results = LauncherSearch.Search("a", Items, new[] { "beta" }, null, Now);

        // Pinned Beta first despite weaker textual match; then Alpha (prefix).
        Assert.Equal(new[] { "beta", "alpha" }, results.Take(2).Select(i => i.Id).ToArray());
    }
}
