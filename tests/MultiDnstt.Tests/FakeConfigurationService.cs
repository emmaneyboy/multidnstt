using MultiDnstt.Core.Configuration;

namespace MultiDnstt.Tests;

/// <summary>In-memory configuration service so tests never touch the real profile store.</summary>
public sealed class FakeConfigurationService : IConfigurationService
{
    private Profile _active = CreateValidProfile();

    public string RootDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "multidnstt-tests");

    public string ProfilesDirectory => Path.Combine(RootDirectory, "profiles");

    public string LogDirectory => Path.Combine(RootDirectory, "logs");

    public AppSettings Settings { get; private set; } = new();

    public Profile? ActiveProfile => _active;

    public event EventHandler? SettingsChanged;

    public event EventHandler<Profile>? ProfileSaved;

    public List<ProfileSummary> Profiles { get; } = new();

    public void Initialize()
    {
    }

    public IReadOnlyList<ProfileSummary> ListProfiles() => Profiles;

    public (IReadOnlyList<ProfileSummary> Profiles, bool ActiveProfileChanged) RefreshProfiles() => (Profiles, false);

    public Profile LoadProfile(string name) =>
        name == _active.Name ? _active.DeepClone() : throw new FileNotFoundException(name);

    public void SaveProfile(Profile profile)
    {
        _active = profile.DeepClone();
        ProfileSaved?.Invoke(this, profile);
    }

    public void UpdateProfile(Profile profile) => SaveProfile(profile);

    public void CreateProfile(Profile profile) => throw new NotSupportedException();

    public Profile JoinProfiles(string name, IReadOnlyList<ProfileJoinSource> sources) => throw new NotSupportedException();

    public Profile RenameProfile(string name, string newName) => throw new NotSupportedException();

    public void DeleteProfile(string name)
    {
    }

    public Profile ImportProfile(string sourcePath) => throw new NotSupportedException();

    public void ExportProfile(string name, string destinationPath)
    {
    }

    public void SelectProfile(string name)
    {
        Settings.ActiveProfile = name;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SaveSettings(AppSettings? updated = null)
    {
        if (updated is not null)
        {
            updated.ActiveProfile = Settings.ActiveProfile;
            Settings = updated;
        }

        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public ValidationResult Validate(Profile profile) => ProfileValidator.Validate(profile);

    public string ProtectSecret(string plaintext) => "enc:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext));

    public string UnprotectSecret(string stored) =>
        stored.StartsWith("enc:", StringComparison.Ordinal)
            ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(stored[4..]))
            : stored;

    public static Profile CreateValidProfile() => new()
    {
        Name = "test",
        CloneCount = 4,
        Dnstt = new DnsttSettings
        {
            Domain = "t.example.com",
            ResolverAddress = "8.8.8.8:53",
            PublicKey = new string('a', 64),
        },
        Ssh = new SshSettings
        {
            Host = "ssh.example.com",
            Port = 22,
            Username = "user",
            Password = "secret",
        },
    };
}
