using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class NetworkSelectorTests
{
    [Fact]
    public void HighestActivityWins()
    {
        var picked = NetworkInstanceSelector.PickActive(new[]
        {
            ("Ethernet", 100.0),
            ("Wi-Fi", 5000.0),
            ("Loopback Pseudo-Interface 1", 10.0),
        });
        Assert.Equal("Wi-Fi", picked);
    }

    [Fact]
    public void VirtualPenaltyPrefersPhysicalAtEqualLoadButBusyTunnelStillWins()
    {
        // Equal real load: physical NIC wins over the virtual one.
        Assert.Equal("Ethernet", NetworkInstanceSelector.PickActive(new[]
        {
            ("Tailscale Tunnel", 1000.0),
            ("Ethernet", 1000.0),
        }));

        // Tunnel carrying 20x traffic: penalty 0.5x cannot hide it.
        Assert.Equal("Tailscale Tunnel", NetworkInstanceSelector.PickActive(new[]
        {
            ("Tailscale Tunnel", 20_000.0),
            ("Ethernet", 1000.0),
        }));
    }

    [Fact]
    public void EmptyAndBlankCandidatesReturnNull()
    {
        Assert.Null(NetworkInstanceSelector.PickActive(Array.Empty<(string, double)>()));
        Assert.Null(NetworkInstanceSelector.PickActive(new[] { ("", 10.0), ("  ", 5.0) }));
    }

    [Fact]
    public void AllZeroActivityIsDeterministicByName()
    {
        var first = NetworkInstanceSelector.PickActive(new[] { ("Wi-Fi", 0.0), ("Ethernet", 0.0) });
        var second = NetworkInstanceSelector.PickActive(new[] { ("Ethernet", 0.0), ("Wi-Fi", 0.0) });
        Assert.Equal(first, second);
    }
}
