using System.Net;
using AlwaysRun.Services;
using Xunit;

namespace AlwaysRun.Tests.Services;

public sealed class InternalNetworkGuardTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.1.2.3", true)]
    [InlineData("10.0.0.166", true)]
    [InlineData("10.255.255.254", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.1.50", true)]
    [InlineData("169.254.10.20", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.127.255.254", true)]
    [InlineData("::1", true)]
    [InlineData("fd12:3456:789a::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::ffff:10.0.0.166", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("172.15.255.255", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.169.1.1", false)]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.128.0.1", false)]
    [InlineData("2001:4860:4860::8888", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    public void IsInternalIpAddress_AllowsOnlyPrivateAndLoopbackRanges(string ipString, bool expected)
    {
        var ip = IPAddress.Parse(ipString);
        Assert.Equal(expected, InternalNetworkGuard.IsInternalIpAddress(ip));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.166", true)]
    [InlineData(" 192.168.1.10 ", true)]
    [InlineData("*", false)]
    [InlineData("+", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("example.com", false)]
    [InlineData("", false)]
    public void TryParseAllowedBindIp_RejectsWildcardsHostnamesAndPublicIps(string raw, bool expected)
    {
        var ok = InternalNetworkGuard.TryParseAllowedBindIp(raw, out var ip);
        Assert.Equal(expected, ok);
        if (expected)
        {
            Assert.NotNull(ip);
        }
    }

    [Fact]
    public void ResolveBindAddresses_FiltersOutPublicIpsAndDeduplicates()
    {
        var warnings = new List<string>();
        var resolved = InternalNetworkGuard.ResolveBindAddresses(
            ["127.0.0.1", "10.0.0.166", "8.8.8.8", "0.0.0.0", "10.0.0.166"],
            onWarning: warnings.Add);

        Assert.Equal(2, resolved.Count);
        Assert.Contains(IPAddress.Loopback, resolved);
        Assert.Contains(IPAddress.Parse("10.0.0.166"), resolved);
        Assert.Equal(2, warnings.Count);
    }

    [Fact]
    public void HostAndOriginChecks_BlockDnsRebindingAndCrossSiteMutations()
    {
        var allowed = InternalNetworkGuard.BuildAllowedHosts(
            [IPAddress.Loopback, IPAddress.Parse("10.0.0.166")],
            machineName: "SERVER01");

        Assert.True(InternalNetworkGuard.IsAllowedHostHeader("10.0.0.166:5080", allowed));
        Assert.True(InternalNetworkGuard.IsAllowedHostHeader("127.0.0.1:5080", allowed));
        Assert.True(InternalNetworkGuard.IsAllowedHostHeader("localhost:5080", allowed));
        Assert.True(InternalNetworkGuard.IsAllowedHostHeader("SERVER01:5080", allowed));
        Assert.False(InternalNetworkGuard.IsAllowedHostHeader("evil.example.com:5080", allowed));
        Assert.False(InternalNetworkGuard.IsAllowedHostHeader("8.8.8.8:5080", allowed));

        Assert.True(InternalNetworkGuard.IsAllowedMutationOrigin("http://10.0.0.166:5080", "same-origin", allowed));
        Assert.True(InternalNetworkGuard.IsAllowedMutationOrigin(null, null, allowed));
        Assert.False(InternalNetworkGuard.IsAllowedMutationOrigin("https://evil.example.com", "cross-site", allowed));
        Assert.False(InternalNetworkGuard.IsAllowedMutationOrigin("http://10.0.0.166:5080", "cross-site", allowed));
        Assert.False(InternalNetworkGuard.IsAllowedMutationOrigin("https://evil.example.com", null, allowed));
    }
}
