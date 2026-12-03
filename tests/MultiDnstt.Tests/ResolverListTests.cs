using MultiDnstt.Core.Configuration;
using Xunit;

namespace MultiDnstt.Tests;

public class ResolverListTests
{
    [Fact]
    public void ValidationChecksEveryAddressInAnEnabledList()
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.CloneCount = 1;
        profile.ResolverList.Mode = ResolverAssignmentMode.Randomly;
        profile.ResolverList.Addresses = ["resolver.test:53", "invalid", " RESOLVER.test:53 "];

        var result = ProfileValidator.Validate(profile);
        Assert.Contains(result.Errors, error => error.Contains("entry #2: UDP resolver must be in host:port form"));
        Assert.Contains(result.Errors, error => error.Contains("entry #3 repeats"));

        profile.ResolverList.Addresses = [];
        Assert.Contains("Add at least one address to the resolver list.", ProfileValidator.Validate(profile).Errors);

        profile.ResolverList.Mode = ResolverAssignmentMode.Manual;
        Assert.True(ProfileValidator.Validate(profile).IsValid);
    }

    [Fact]
    public void LegacyProfilesStayManualAndResolverListEditsRoundTrip()
    {
        var root = Directory.CreateTempSubdirectory("multidnstt-resolver-list-").FullName;
        try
        {
            var configuration = new ConfigurationService(new DpapiSecretProtector(), root);
            configuration.Initialize();
            File.WriteAllText(Path.Combine(configuration.ProfilesDirectory, "legacy.json"),
                """{ "name": "legacy", "dnstt": { "resolverType": "udp", "resolverAddress": "192.0.2.53:53" } }""");

            var profile = configuration.LoadProfile("legacy");
            Assert.Equal(ResolverAssignmentMode.Manual, profile.ResolverList.Mode);
            Assert.Equal("192.0.2.53:53", profile.ForClone(0).Dnstt.ResolverAddress);

            profile.ResolverList = new()
            {
                Mode = ResolverAssignmentMode.Evenly,
                Addresses = ["resolver.test:53", "[2001:db8::53]:53"],
            };
            configuration.SaveProfile(profile);
            configuration.SelectProfile("legacy");

            var list = configuration.ActiveProfile!.ResolverList;
            Assert.Equal(ResolverAssignmentMode.Evenly, list.Mode);
            Assert.Equal(profile.ResolverList.Addresses, list.Addresses);
            list.Addresses[0] = "unsaved.test:53";
            Assert.Equal(profile.ResolverList.Addresses, configuration.ActiveProfile!.ResolverList.Addresses);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void LegacyEncryptedResolversRequireNewUdpAddresses()
    {
        var root = Directory.CreateTempSubdirectory("multidnstt-legacy-resolvers-").FullName;
        try
        {
            var configuration = new ConfigurationService(new DpapiSecretProtector(), root);
            configuration.Initialize();
            File.WriteAllText(Path.Combine(configuration.ProfilesDirectory, "legacy.json"), """
                {
                  "name": "legacy",
                  "dnstt": { "resolverType": "doh", "resolverAddress": "https://resolver.test/dns-query" },
                  "resolverList": { "mode": "evenly", "type": "dot", "addresses": ["resolver.test:853"] },
                  "cloneOverrides": {
                    "1": { "dnstt": { "domain": "second.test", "resolverType": 2, "resolverAddress": "old.test:853" } },
                    "2": { "resolver": { "Type": "dot", "Address": "third.test:853" } },
                    "3": { "resolver": { "type": 0, "address": "udp.test:53" } }
                  },
                  "tun2socks": { "logLevel": "warn", "restApi": "127.0.0.1:10809" }
                }
                """);

            var profile = configuration.LoadProfile("legacy");
            Assert.Equal(ResolverAssignmentMode.Evenly, profile.ResolverList.Mode);
            Assert.Empty(profile.ResolverList.Addresses);
            Assert.Empty(profile.Dnstt.ResolverAddress);
            Assert.Empty(profile.CloneOverrides[1].Dnstt!.ResolverAddress);
            Assert.Equal("second.test", profile.CloneOverrides[1].Dnstt!.Domain);
            Assert.Empty(profile.CloneOverrides[2].Resolver!.Address);
            Assert.Equal("udp.test:53", profile.CloneOverrides[3].Resolver!.Address);
            Assert.Equal("warn", profile.HevSocks5Tunnel.LogLevel);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
