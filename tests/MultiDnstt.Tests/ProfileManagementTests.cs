using System.Text.Json.Nodes;
using MultiDnstt.Core.Configuration;
using Xunit;

namespace MultiDnstt.Tests;

public sealed class ProfileManagementTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("multidnstt-profiles-");
    private readonly ConfigurationService _configuration;

    public ProfileManagementTests()
    {
        _configuration = OpenStore();
    }

    [Fact]
    public void JoinCopiesTheRequestedClonesAndTheirEffectiveSettingsIntoAnIndependentProfile()
    {
        var first = NewProfile("A");
        first.CloneCount = 2;
        first.Network.Mode = TunnelMode.SocksOnly;
        first.Ports.CloneSocksPortBase = 35000;
        first.ResolverList = new() { Mode = ResolverAssignmentMode.Evenly, Addresses = ["one.test:53", "two.test:53"] };
        first.CloneOverrides[1] = new CloneSettings
        {
            Dnstt = first.Dnstt with { Domain = "override.test" },
            Ssh = first.Ssh with { Password = "first-clone-password" },
        };
        var second = NewProfile("B");
        second.Dnstt.Domain = "other.test";
        second.Ssh.Host = "other-ssh.test";
        second.Ssh.PrivateKeyPassphrase = "second-key-passphrase";
        second.CloneOverrides[0] = new CloneSettings { Resolver = new("override-resolver.test:53") };
        _configuration.CreateProfile(first);
        _configuration.CreateProfile(second);
        _configuration.SelectProfile(first.Name);

        var joined = _configuration.JoinProfiles("A and B", [new("A", 3), new("B", 2)]);
        Assert.Equal(5, joined.CloneCount);
        Assert.Equal(first.Name, _configuration.ActiveProfile!.Name);
        Assert.Equal(2, _configuration.LoadProfile("A").CloneCount);
        Assert.Equal(4, _configuration.LoadProfile("B").CloneCount);

        _configuration.RenameProfile("A", "Renamed A");
        _configuration.DeleteProfile("B");
        var saved = OpenStore().LoadProfile(joined.Name);
        Assert.Equal(5, saved.CloneCount);
        Assert.Equal(first.Network.Mode, saved.Network.Mode);
        Assert.Equal(first.Ports.CloneSocksPortBase, saved.Ports.CloneSocksPortBase);
        Assert.Equal(ResolverAssignmentMode.Manual, saved.ResolverList.Mode);
        var expected = new[] { first.ForClone(0), first.ForClone(1), first.ForClone(0), second.ForClone(0), second.ForClone(1) };
        for (var id = 0; id < expected.Length; id++)
        {
            var clone = saved.ForClone(id);
            Assert.Equal(expected[id].Dnstt, clone.Dnstt);
            Assert.Equal(expected[id].Ssh, clone.Ssh);
        }
        Assert.True(_configuration.Validate(saved).IsValid);

        var json = File.ReadAllText(ProfilePath(saved.Name));
        Assert.Contains("enc:", json);
        Assert.DoesNotContain("first-clone-password", json);
        Assert.DoesNotContain("second-key-passphrase", json);
        var exported = Path.Combine(_root.FullName, "export.json");
        _configuration.ExportProfile(saved.Name, exported);
        var imported = _configuration.ImportProfile(exported);
        Assert.All(imported.AllSshSettings(), ssh =>
        {
            Assert.Empty(ssh.Password);
            Assert.Empty(ssh.PrivateKeyPassphrase);
        });
        Assert.Equal("first-clone-password", _configuration.LoadProfile(saved.Name).ForClone(1).Ssh.Password);
    }

    [Fact]
    public void JoinRejectsInvalidCountsAndNameConflictsWithoutWritingAProfile()
    {
        _configuration.CreateProfile(NewProfile("A"));
        _configuration.CreateProfile(NewProfile("B"));

        Assert.Throws<InvalidOperationException>(() => _configuration.JoinProfiles("Empty", [new("A", 1), new("B", 0)]));
        Assert.Throws<InvalidOperationException>(() => _configuration.JoinProfiles("Over limit", [new("A", CloneLimits.Maximum), new("B", 1)]));
        Assert.Throws<InvalidOperationException>(() => _configuration.JoinProfiles("Repeated source", [new("A", 1), new("a", 1)]));
        Assert.Throws<InvalidOperationException>(() => _configuration.JoinProfiles("b", [new("A", 1), new("B", 1)]));
        Assert.Throws<InvalidOperationException>(() => _configuration.CreateProfile(NewProfile(" b ")));
        Assert.Throws<FileNotFoundException>(() => _configuration.JoinProfiles("Missing source", [new("A", 1), new("Missing", 1)]));
        Assert.Equal(3, _configuration.ListProfiles().Count);

        var joined = _configuration.JoinProfiles("At limit", [new("A", CloneLimits.Maximum - 1), new("B", 1)]);
        Assert.Equal(CloneLimits.Maximum, _configuration.LoadProfile(joined.Name).CloneCount);
    }

    [Fact]
    public void RenamePreservesStoredSettingsAndSelectionThroughRestart()
    {
        var profile = NewProfile("Original");
        _configuration.CreateProfile(profile);
        _configuration.SelectProfile(profile.Name);
        var original = JsonNode.Parse(File.ReadAllText(ProfilePath(profile.Name)))!;
        original["legacySetting"] = "keep me";
        File.WriteAllText(ProfilePath(profile.Name), original.ToJsonString());

        var renamed = _configuration.RenameProfile(profile.Name, "  New:name  ");
        Assert.Equal("New_name", renamed.Name);
        Assert.Equal(renamed.Name, _configuration.ActiveProfile!.Name);
        Assert.Equal(renamed.Name, _configuration.Settings.ActiveProfile);
        Assert.Equal(profile.CreatedUtc, renamed.CreatedUtc);
        Assert.Throws<FileNotFoundException>(() => _configuration.LoadProfile(profile.Name));
        var stored = JsonNode.Parse(File.ReadAllText(ProfilePath(renamed.Name)))!;
        Assert.True(JsonNode.DeepEquals(original["ssh"], stored["ssh"]));
        Assert.Equal("keep me", stored["legacySetting"]!.GetValue<string>());

        var restarted = OpenStore();
        Assert.Equal(renamed.Name, restarted.ActiveProfile!.Name);
        restarted.RenameProfile(renamed.Name, "new_name");
        Assert.Equal("new_name", OpenStore().ActiveProfile!.Name);
        Assert.Contains(Directory.GetFiles(restarted.ProfilesDirectory), path => Path.GetFileName(path) == "new_name.json");
        Assert.Throws<InvalidOperationException>(() => restarted.RenameProfile("Default", "NEW:NAME"));
        Assert.Equal("Default", restarted.LoadProfile("Default").Name);
        restarted.RenameProfile("Default", "Starter");
        Assert.Equal("new_name", restarted.ActiveProfile!.Name);
        Assert.Equal(2, restarted.ListProfiles().Count);
    }

    [Theory]
    [InlineData("Different")]
    [InlineData("original")]
    public void RenameRollsBackIfTheActiveSelectionCannotBeSaved(string newName)
    {
        var profile = NewProfile("Original");
        _configuration.CreateProfile(profile);
        _configuration.SelectProfile(profile.Name);
        var original = File.ReadAllText(ProfilePath(profile.Name));

        using (File.Open(Path.Combine(_root.FullName, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => _configuration.RenameProfile(profile.Name, newName));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }

        Assert.Equal(original, File.ReadAllText(ProfilePath(profile.Name)));
        Assert.Equal(profile.Name, _configuration.ActiveProfile!.Name);
        Assert.Equal(profile.Name, OpenStore().Settings.ActiveProfile);
        Assert.Equal(2, _configuration.ListProfiles().Count);
        Assert.Empty(Directory.GetFiles(_configuration.ProfilesDirectory, "*.tmp"));
    }

    [Fact]
    public void RenamingAFileUpdatesItsIdentityAndDeleteUsesTheSameName()
    {
        var profile = NewProfile("Original");
        _configuration.CreateProfile(profile);
        _configuration.SelectProfile(profile.Name);
        var original = File.ReadAllText(ProfilePath(profile.Name));
        File.Move(ProfilePath(profile.Name), ProfilePath("Moved."));

        var (profiles, activeChanged) = _configuration.RefreshProfiles();
        Assert.True(activeChanged);
        Assert.Equal(new[] { "Default", "Moved." }, profiles.Select(summary => summary.Name).Order());
        Assert.Equal("Moved.", _configuration.ActiveProfile!.Name);
        Assert.Equal("Moved.", _configuration.LoadProfile("MOVED.").Name);
        Assert.Throws<FileNotFoundException>(() => _configuration.LoadProfile(profile.Name));
        Assert.Throws<FileNotFoundException>(() => _configuration.UpdateProfile(profile));
        Assert.Equal(original, File.ReadAllText(ProfilePath("Moved.")));
        Assert.Equal("Moved.", OpenStore().ActiveProfile!.Name);

        var edited = _configuration.LoadProfile("Moved.");
        edited.CloneCount = 3;
        _configuration.UpdateProfile(edited);
        Assert.False(File.Exists(ProfilePath("Moved")));
        Assert.Equal(3, _configuration.LoadProfile("Moved.").CloneCount);

        _configuration.DeleteProfile("Moved.");
        Assert.Equal("Default", Assert.Single(_configuration.ListProfiles()).Name);
        Assert.Equal("Default", _configuration.ActiveProfile!.Name);
    }

    [Fact]
    public void RefreshClearsAnExternallyDeletedLastProfileAndDoesNotRecreateItOnRestart()
    {
        File.Delete(ProfilePath("Default"));
        var (profiles, activeChanged) = _configuration.RefreshProfiles();

        Assert.Empty(profiles);
        Assert.True(activeChanged);
        Assert.Null(_configuration.ActiveProfile);
        var restarted = OpenStore();
        Assert.Empty(restarted.ListProfiles());
        Assert.Null(restarted.ActiveProfile);

        _configuration.CreateProfile(NewProfile("New profile"));
        _configuration.RefreshProfiles();
        Assert.Equal("New profile", _configuration.ActiveProfile!.Name);
        Assert.Equal("New profile", OpenStore().ActiveProfile!.Name);
    }

    [Fact]
    public void StartupFindsTheActiveProfileWhenItsFileWasRenamedWhileTheAppWasClosed()
    {
        _configuration.CreateProfile(NewProfile("Original"));
        _configuration.SelectProfile("Original");
        _configuration.CreateProfile(NewProfile("Other"));
        File.Move(ProfilePath("Original"), ProfilePath("Renamed"));

        var restarted = OpenStore();
        Assert.Equal("Renamed", restarted.ActiveProfile!.Name);
        Assert.Equal("Renamed", restarted.Settings.ActiveProfile);
        Assert.DoesNotContain(restarted.ListProfiles(), summary => summary.Name == "Original");
    }

    private static Profile NewProfile(string name)
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.Name = name;
        return profile;
    }

    private ConfigurationService OpenStore()
    {
        var configuration = new ConfigurationService(new DpapiSecretProtector(), _root.FullName);
        configuration.Initialize();
        return configuration;
    }

    private string ProfilePath(string name) => Path.Combine(_configuration.ProfilesDirectory, name + ".json");

    public void Dispose() => _root.Delete(recursive: true);
}
