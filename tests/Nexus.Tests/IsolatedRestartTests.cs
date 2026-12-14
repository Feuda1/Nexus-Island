using Nexus.Core;
using NexusIsland.Platform;
using Xunit;

namespace Nexus.Tests;

public class IsolatedRestartTests
{
    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 3)]
    [InlineData(2, 9)]
    [InlineData(5, 9)]
    public void RestartDelay_Backoff(int attempt, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), IsolatedModuleHost.RestartDelay(attempt));
    }

    [Fact]
    public void RestartBudget_IsBounded()
    {
        Assert.Equal(3, IsolatedModuleHost.MaxRestartAttempts);
    }

    [Fact]
    public void JobLimits_CanBeCreatedAndDisposed()
    {
        // No Assign here: assigning the test host itself to a capped job could
        // get it killed. Construction/disposal still exercises the P/Invokes
        // for CreateJobObject + SetInformationJobObject.
        using (new ModuleJobLimits(64UL * 1024 * 1024))
        {
        }
    }

    [Fact]
    public void Settings_AutoRestartDefaultsOnAndSanitizes()
    {
        Assert.True(new IslandSettings().Sanitized().AutoRestartIsolatedModules);
        Assert.False(new IslandSettings { AutoRestartIsolatedModules = false }.Sanitized().AutoRestartIsolatedModules);
    }
}
