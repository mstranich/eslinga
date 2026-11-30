using Eslinga.Core.Networking;
using Xunit;

namespace Eslinga.Tests;

public sealed class FirewallManagerTests
{
    [Theory]
    [InlineData("Private", FirewallManager.ProfilePrivate)]
    [InlineData("Public", FirewallManager.ProfilePublic)]
    [InlineData("Domain", FirewallManager.ProfileDomain)]
    [InlineData("Any", FirewallManager.ProfileAll)]
    [InlineData("All", FirewallManager.ProfileAll)]
    [InlineData("Domain, Private", FirewallManager.ProfileDomain | FirewallManager.ProfilePrivate)]
    public void ParseProfileMask_ParsesSupportedProfiles(string profile, int expectedMask)
    {
        Assert.Equal(expectedMask, FirewallManager.ParseProfileMask(profile));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("UnknownProfile")]
    [InlineData("Private,Invalid")]
    public void ParseProfileMask_RejectsInvalidProfiles(string profile)
    {
        Assert.ThrowsAny<ArgumentException>(() => FirewallManager.ParseProfileMask(profile));
    }

    [Theory]
    [InlineData("bwd LAN: 8080/tcp", "bwd LAN", true, 8080, LanProtocol.Tcp)]
    [InlineData("Eslinga LAN: 51413/udp", "Eslinga LAN", true, 51413, LanProtocol.Udp)]
    [InlineData("bwd LAN: 443/TCP", "bwd LAN", true, 443, LanProtocol.Tcp)]
    [InlineData("Manual Rule 8080/tcp", "bwd LAN", false, 0, LanProtocol.Tcp)]
    [InlineData("bwd LAN: 8080/sctp", "bwd LAN", false, 0, LanProtocol.Tcp)]
    [InlineData("bwd LAN: 70000/tcp", "bwd LAN", false, 0, LanProtocol.Tcp)]
    [InlineData("bwd LAN: 0/tcp", "bwd LAN", false, 0, LanProtocol.Tcp)]
    [InlineData("Eslinga LAN: 8080/tcp", "bwd LAN", false, 0, LanProtocol.Tcp)]
    public void TryParseManagedRuleName_StrictlyFiltersByConfiguredPrefix(
        string ruleName,
        string prefix,
        bool expectedMatch,
        int expectedPort,
        LanProtocol expectedProtocol)
    {
        bool matched = FirewallManager.TryParseManagedRuleName(ruleName, prefix, out LanPortKey key);

        Assert.Equal(expectedMatch, matched);
        if (expectedMatch)
        {
            Assert.Equal(new LanPortKey(expectedPort, expectedProtocol), key);
        }
    }

    [Fact]
    public async Task GetManagedRulesAsync_ComInteropSmokeTest_EnumeratesSafely()
    {
        FirewallManager manager = new();
        IReadOnlyList<ManagedFirewallRule> rules = await manager.GetManagedRulesAsync(
            $"__eslinga_nonexistent_{Guid.NewGuid():N}");

        Assert.Empty(rules);
    }
}
