using MultiDnstt.Core.Configuration;
using Xunit;

namespace MultiDnstt.Tests;

public class ProfileValidatorTests
{
    [Fact]
    public void ValidProfile_Passes()
    {
        var result = ProfileValidator.Validate(FakeConfigurationService.CreateValidProfile());
        Assert.True(result.IsValid, string.Join(" ", result.Errors));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public void CloneCount_OutOfRange_Fails(int count)
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.CloneCount = count;
        Assert.False(ProfileValidator.Validate(profile).IsValid);
    }

    [Fact]
    public void CloneCount_UpTo64_IsAllowed()
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.CloneCount = 64;
        Assert.True(ProfileValidator.Validate(profile).IsValid);
    }

    [Fact]
    public void NonDefaultLoadBalancerPort_Fails()
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.Ports.LoadBalancerPort = 10809;
        var result = ProfileValidator.Validate(profile);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("10808"));
    }

    [Fact]
    public void MissingSshCredentials_Fails()
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.Ssh.Password = string.Empty;
        Assert.False(ProfileValidator.Validate(profile).IsValid);
    }

    [Fact]
    public void ShortPublicKey_Fails()
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.Dnstt.PublicKey = "abcd";
        var result = ProfileValidator.Validate(profile);
        Assert.Contains(result.Errors, e => e.Contains("64 hexadecimal"));
    }

    [Fact]
    public void MissingDomain_Fails()
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.Dnstt.Domain = " ";
        Assert.False(ProfileValidator.Validate(profile).IsValid);
    }

    [Fact]
    public void OverlappingPortRanges_Fail()
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.Ports.CloneSocksPortBase = 20003; // overlaps 20000..20003 dnstt range
        Assert.False(ProfileValidator.Validate(profile).IsValid);
    }

    [Fact]
    public void SplitTunnelWithoutRoutes_Fails()
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.Network.Mode = TunnelMode.SplitTunnel;
        Assert.False(ProfileValidator.Validate(profile).IsValid);
    }

    [Fact]
    public void ResolverUrl_FailsUdpValidation()
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.Dnstt.ResolverAddress = "https://resolver.test:443/dns-query";
        Assert.Contains(ProfileValidator.Validate(profile).Errors, error => error.Contains("UDP resolver must be in host:port form"));
    }
}
