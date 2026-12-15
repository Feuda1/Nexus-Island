using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class NotificationBadgeTests
{
    [Theory]
    [InlineData(0, "")]
    [InlineData(long.MinValue, "")]
    [InlineData(-1, "")]
    [InlineData(-1000, "")]
    [InlineData(1, "1")]
    [InlineData(9, "9")]
    [InlineData(10, "10")]
    [InlineData(42, "42")]
    [InlineData(99, "99")]
    [InlineData(100, "99+")]
    [InlineData(12345, "99+")]
    public void Format_CapsAt99Plus(long unread, string expected)
    {
        Assert.Equal(expected, NotificationBadge.Format(unread));
    }

    [Fact]
    public void Format_LongMax_IsCapped()
    {
        Assert.Equal("99+", NotificationBadge.Format(long.MaxValue));
    }
}
