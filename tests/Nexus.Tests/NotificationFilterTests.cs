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
}
