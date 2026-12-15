using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class NotificationFilterTests
{
    private static IslandNotification N(NotificationPriority p, string title = "t") =>
        new(title, "body", p);

    [Theory]
    [InlineData(NotificationPriority.Low, NotificationFilterKind.All, true)]
    [InlineData(NotificationPriority.Normal, NotificationFilterKind.All, true)]
    [InlineData(NotificationPriority.High, NotificationFilterKind.All, true)]
    [InlineData(NotificationPriority.Low, NotificationFilterKind.Important, false)]
    [InlineData(NotificationPriority.Normal, NotificationFilterKind.Important, true)]
    [InlineData(NotificationPriority.High, NotificationFilterKind.Important, true)]
    public void Matches_Matrix(NotificationPriority priority, NotificationFilterKind filter, bool expected)
    {
        Assert.Equal(expected, NotificationFilter.Matches(priority, filter));
    }

    [Fact]
    public void Apply_Important_KeepsOrderAndDropsLow()
    {
        var items = new[]
        {
            N(NotificationPriority.Low, "low-1"),
            N(NotificationPriority.High, "high-1"),
            N(NotificationPriority.Low, "low-2"),
            N(NotificationPriority.Normal, "norm-1"),
        };

        var filtered = NotificationFilter.Apply(items, NotificationFilterKind.Important);

        Assert.Equal(new[] { "high-1", "norm-1" }, filtered.Select(i => i.Title).ToArray());
    }

    [Fact]
    public void Apply_All_ReturnsInputUnchanged()
    {
        var items = new[] { N(NotificationPriority.Low), N(NotificationPriority.High) };

        var result = NotificationFilter.Apply(items, NotificationFilterKind.All);

        Assert.Same(items, result);
    }

    [Fact]
    public void Apply_EmptyOrAllLow_ImportantIsEmpty()
    {
        Assert.Empty(NotificationFilter.Apply(Array.Empty<IslandNotification>(), NotificationFilterKind.Important));
        Assert.Empty(NotificationFilter.Apply(
            new[] { N(NotificationPriority.Low), N(NotificationPriority.Low) },
            NotificationFilterKind.Important));
    }

    // NOTIF-8: free-text match over title OR body.
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("cpu", true)]
    [InlineData("CPU", true)]          // case-insensitive
    [InlineData("  cpu  ", true)]      // query trimmed
    [InlineData("banana", false)]
    public void MatchesText_TitleOrBody(string? query, bool expected)
    {
        var item = new IslandNotification("CPU warning", "load average high", NotificationPriority.Normal);
        Assert.Equal(expected, NotificationFilter.MatchesText(item, query));
    }

    [Fact]
    public void MatchesText_BodyOnlyHit()
    {
        var item = new IslandNotification("Заголовок", "тело про диск", NotificationPriority.Low);
        Assert.True(NotificationFilter.MatchesText(item, "ДИСК")); // Cyrillic case-insensitive
        Assert.False(NotificationFilter.MatchesText(item, "процессор"));
    }

    [Fact]
    public void Apply_KindAndText_Combined()
    {
        var items = new[]
        {
            new IslandNotification("cpu hot", "x", NotificationPriority.Low),
            new IslandNotification("cpu warn", "x", NotificationPriority.High),
            new IslandNotification("disk warn", "x", NotificationPriority.High),
        };

        var result = NotificationFilter.Apply(items, NotificationFilterKind.Important, "cpu");

        Assert.Equal(1, result.Count);
        Assert.Equal("cpu warn", result[0].Title);
    }

    [Fact]
    public void Apply_BlankQuery_TextIsNoOp()
    {
        var items = new[] { N(NotificationPriority.Low, "a"), N(NotificationPriority.High, "b") };
        Assert.Equal(2, NotificationFilter.Apply(items, NotificationFilterKind.All, "  ").Count);
        Assert.Single(NotificationFilter.Apply(items, NotificationFilterKind.Important, null));
    }
}
