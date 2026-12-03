using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MultiDnstt.Core.Configuration;

/// <summary>Application wide settings that are not part of a profile.</summary>
public sealed class AppSettings
{
    public string ActiveProfile { get; set; } = "Default";

    /// <summary>Directory that contains dnstt-client.exe, hev-socks5-tunnel.exe and wintun.dll.</summary>
    public string BinariesPath { get; set; } = string.Empty;

    public bool AutoConnectOnStart { get; set; } = false;

    public bool MinimizeToTray { get; set; } = false;

    public int LogRetentionDays { get; set; } = 7;

    public bool ShowDebugLogs { get; set; } = false;

    public int MaxLogEntries { get; set; } = 4000;

    public AppearanceSettings Appearance { get; set; } = new();
}

public interface IConfigurationService
{
    string RootDirectory { get; }

    string ProfilesDirectory { get; }

    string LogDirectory { get; }

    AppSettings Settings { get; }

    Profile? ActiveProfile { get; }

    event EventHandler? SettingsChanged;

    event EventHandler<Profile>? ProfileSaved;

    void Initialize();

    IReadOnlyList<ProfileSummary> ListProfiles();

    (IReadOnlyList<ProfileSummary> Profiles, bool ActiveProfileChanged) RefreshProfiles();

    Profile LoadProfile(string name);

    void SaveProfile(Profile profile);

    void UpdateProfile(Profile profile);

    void CreateProfile(Profile profile);

    Profile JoinProfiles(string name, IReadOnlyList<ProfileJoinSource> sources);

    Profile RenameProfile(string name, string newName);

    void DeleteProfile(string name);

    /// <summary>Imports a JSON file into the profile store and returns the stored profile.</summary>
    Profile ImportProfile(string sourcePath);

    void ExportProfile(string name, string destinationPath);

    void SelectProfile(string name);

    void SaveSettings(AppSettings? updated = null);

    ValidationResult Validate(Profile profile);

    string ProtectSecret(string plaintext);

    string UnprotectSecret(string stored);
}

public sealed class ConfigurationService : IConfigurationService
{
    public const string DefaultProfileName = "Default";

    private readonly ISecretProtector _protector;
    private readonly string _rootDirectory;
    private readonly object _gate = new();
    private StoredProfile? _activeProfile;
    private bool _initialized;

    private sealed record StoredProfile(Profile Profile, string? EmbeddedName, DateTime LastWriteUtc)
    {
        public ProfileSummary Summary => new(Profile.Name, Profile.CloneCount, Profile.Ssh.Host, LastWriteUtc);
    }

    public ConfigurationService(ISecretProtector protector)
        : this(protector, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiDnstt"))
    {
    }

    public ConfigurationService(ISecretProtector protector, string rootDirectory)
    {
        _protector = protector;
        _rootDirectory = rootDirectory;
    }

    public string RootDirectory { get; private set; } = string.Empty;

    public string ProfilesDirectory { get; private set; } = string.Empty;

    public string LogDirectory { get; private set; } = string.Empty;

    public AppSettings Settings { get; private set; } = new();

    public Profile? ActiveProfile
    {
        get { lock (_gate) { return _activeProfile?.Profile.DeepClone(); } }
    }

    public event EventHandler? SettingsChanged;

    public event EventHandler<Profile>? ProfileSaved;

    public void Initialize()
    {
        lock (_gate)
        {
            if (_initialized)
            {
                return;
            }

            RootDirectory = _rootDirectory;
            ProfilesDirectory = Path.Combine(RootDirectory, "profiles");
            LogDirectory = Path.Combine(RootDirectory, "logs");

            Directory.CreateDirectory(RootDirectory);
            Directory.CreateDirectory(ProfilesDirectory);
            Directory.CreateDirectory(LogDirectory);

            var savedSettings = LoadSettings();
            Settings = savedSettings ?? new AppSettings();

            _initialized = true;
            var profiles = ReadStoredProfiles();
            if (profiles.Count == 0 && savedSettings is null)
            {
                var name = MakeUniqueName(DefaultProfileName);
                SaveProfile(new Profile { Name = name });
                profiles = ReadStoredProfiles();
            }

            PersistSelection(FindActiveProfile(profiles));
        }
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<ProfileSummary> ListProfiles()
    {
        EnsureInitialized();
        lock (_gate)
        {
            return ReadStoredProfiles().Select(profile => profile.Summary).ToArray();
        }
    }

    public (IReadOnlyList<ProfileSummary> Profiles, bool ActiveProfileChanged) RefreshProfiles()
    {
        EnsureInitialized();
        IReadOnlyList<ProfileSummary> summaries;
        bool selectionChanged;
        bool activeProfileChanged;
        lock (_gate)
        {
            var profiles = ReadStoredProfiles();
            summaries = profiles.Select(profile => profile.Summary).ToArray();
            var active = FindActiveProfile(profiles);
            selectionChanged = Settings.ActiveProfile != (active?.Profile.Name ?? string.Empty);
            activeProfileChanged = selectionChanged || _activeProfile?.LastWriteUtc != active?.LastWriteUtc;
            if (selectionChanged)
            {
                PersistSelection(active);
            }
            else
            {
                _activeProfile = active;
            }
        }

        if (selectionChanged)
        {
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
        return (summaries, activeProfileChanged);
    }

    public Profile LoadProfile(string name)
    {
        EnsureInitialized();
        lock (_gate)
        {
            return ReadStoredProfile(ExistingProfilePath(name)).Profile;
        }
    }

    public void SaveProfile(Profile profile) => SaveProfile(profile, overwrite: true);

    public void UpdateProfile(Profile profile) => SaveProfile(profile, overwrite: true, requireExisting: true);

    public void CreateProfile(Profile profile) => SaveProfile(profile, overwrite: false);

    private void SaveProfile(Profile profile, bool overwrite, bool requireExisting = false)
    {
        EnsureInitialized();
        lock (_gate)
        {
            SaveProfileCore(profile, overwrite, requireExisting);
        }

        ProfileSaved?.Invoke(this, profile.DeepClone());
    }

    public Profile JoinProfiles(string name, IReadOnlyList<ProfileJoinSource> sources)
    {
        EnsureInitialized();
        name = RequireName(name);
        var cloneCount = sources.Sum(source => (long)source.CloneCount);
        if (sources.Any(source => source.CloneCount < CloneLimits.Minimum) || cloneCount > CloneLimits.Maximum)
        {
            throw new InvalidOperationException($"Choose positive clone counts totaling at most {CloneLimits.Maximum}.");
        }

        if (sources.Count < 2 || sources.Any(source => string.IsNullOrEmpty(source.Name)) ||
            sources.Select(source => source.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sources.Count)
        {
            throw new InvalidOperationException("Choose at least two different source profiles.");
        }

        Profile joined;
        lock (_gate)
        {
            var selected = sources.Select(source => (Profile: LoadProfile(source.Name), source.CloneCount)).ToArray();
            joined = selected[0].Profile.DeepClone();
            joined.Name = name;
            joined.CloneCount = (int)cloneCount;
            joined.CreatedUtc = DateTime.UtcNow;
            // Keep each copied clone's effective resolver, including assignments from a source's list.
            joined.ResolverList.Mode = ResolverAssignmentMode.Manual;
            joined.CloneOverrides.Clear();
            foreach (var (profile, count) in selected)
            {
                for (var id = 0; id < count; id++)
                {
                    var clone = profile.ForClone(id % profile.CloneCount);
                    joined.CloneOverrides.Add(joined.CloneOverrides.Count, new CloneSettings
                    {
                        Dnstt = clone.Dnstt,
                        Ssh = clone.Ssh,
                    });
                }
            }

            SaveProfileCore(joined, overwrite: false);
        }

        ProfileSaved?.Invoke(this, joined.DeepClone());
        return joined;
    }

    public Profile RenameProfile(string name, string newName)
    {
        EnsureInitialized();
        newName = RequireName(newName);
        Profile renamed;
        bool wasActive;
        lock (_gate)
        {
            var sourcePath = ExistingProfilePath(name);
            var destinationPath = ProfilePath(newName);
            var sourceName = Path.GetFileNameWithoutExtension(sourcePath);
            var sameFile = string.Equals(sourcePath, destinationPath, StringComparison.OrdinalIgnoreCase);
            var data = ReadProfileJson(sourcePath);
            renamed = ReadProfile((JsonObject)data.DeepClone());
            if (sourceName == newName)
            {
                renamed.Name = sourceName;
                return renamed;
            }

            if (!sameFile)
            {
                EnsureNameAvailable(newName);
            }

            wasActive = SameName(_activeProfile?.Profile.Name, sourceName);
            renamed.Name = newName;
            renamed.ModifiedUtc = DateTime.UtcNow;
            // A rename only changes metadata. Preserve the stored credentials and any legacy fields.
            data["name"] = newName;
            data["modifiedUtc"] = JsonValue.Create(renamed.ModifiedUtc);

            var backupPath = TemporaryPath(sourcePath);
            try
            {
                if (sameFile)
                {
                    File.Copy(sourcePath, backupPath);
                }

                WriteJson(destinationPath, data, overwrite: sameFile);
            }
            catch
            {
                DeleteRenameBackup(backupPath);
                throw;
            }

            try
            {
                if (!sameFile)
                {
                    File.Move(sourcePath, backupPath);
                }

                if (wasActive)
                {
                    PersistSelection(new StoredProfile(renamed.DeepClone(), newName, File.GetLastWriteTimeUtc(destinationPath)));
                }
            }
            catch
            {
                if (File.Exists(backupPath))
                {
                    File.Move(backupPath, sourcePath, overwrite: sameFile);
                }

                if (!sameFile)
                {
                    File.Delete(destinationPath);
                }
                throw;
            }

            DeleteRenameBackup(backupPath);
        }

        ProfileSaved?.Invoke(this, renamed.DeepClone());
        if (wasActive)
        {
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
        return renamed;
    }

    public void DeleteProfile(string name)
    {
        EnsureInitialized();
        bool wasActive;
        lock (_gate)
        {
            var path = ExistingProfilePath(name);
            var sourceName = Path.GetFileNameWithoutExtension(path);
            var profiles = ReadStoredProfiles();
            if (!profiles.Any(profile => !SameName(profile.Profile.Name, sourceName)))
            {
                throw new InvalidOperationException("At least one profile must exist.");
            }

            File.Delete(path);
            wasActive = SameName(Settings.ActiveProfile, sourceName);
            if (wasActive)
            {
                PersistSelection(FindActiveProfile(ReadStoredProfiles()));
            }
        }

        if (wasActive)
        {
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public Profile ImportProfile(string sourcePath)
    {
        EnsureInitialized();
        Profile profile;
        lock (_gate)
        {
            var fullPath = Path.GetFullPath(sourcePath);
            profile = ReadProfileFile(fullPath);
            var overwrite = SameName(Path.GetDirectoryName(fullPath), Path.GetFullPath(ProfilesDirectory)) &&
                SameName(Path.GetExtension(fullPath), ".json");
            if (overwrite)
            {
                profile.Name = Path.GetFileNameWithoutExtension(fullPath);
            }
            else
            {
                profile.Name = MakeUniqueName(profile.Name);
            }

            // Never trust an imported file with a valid looking but wrong LB port.
            profile.Ports.LoadBalancerPort = PortSettings.CentralSocksPort;
            SaveProfileCore(profile, overwrite);
        }

        ProfileSaved?.Invoke(this, profile.DeepClone());
        return profile;
    }

    public void ExportProfile(string name, string destinationPath)
    {
        EnsureInitialized();
        var profile = LoadProfile(name);

        foreach (var ssh in profile.AllSshSettings())
        {
            ssh.Password = string.Empty;
            ssh.PrivateKeyPassphrase = string.Empty;
        }

        WriteJson(destinationPath, profile);
    }

    public void SelectProfile(string name)
    {
        EnsureInitialized();
        lock (_gate)
        {
            PersistSelection(ReadStoredProfile(ExistingProfilePath(name)));
        }

        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SaveSettings(AppSettings? updated = null)
    {
        EnsureInitialized();
        lock (_gate)
        {
            if (updated is not null)
            {
                // The Settings page may have been opened before the active profile changed.
                updated.ActiveProfile = Settings.ActiveProfile;
            }

            var toSave = updated ?? Settings;
            WriteJson(SettingsPath(), toSave);
            Settings = toSave;
        }
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public ValidationResult Validate(Profile profile) => ProfileValidator.Validate(profile);

    public string ProtectSecret(string plaintext) => _protector.Protect(plaintext);

    public string UnprotectSecret(string stored) => _protector.Unprotect(stored);

    private string SettingsPath() => Path.Combine(RootDirectory, "settings.json");

    private string ProfilePath(string name) => Path.Combine(ProfilesDirectory, SanitizeName(name) + ".json");

    private string[] ProfileFiles()
    {
        try { return Directory.GetFiles(ProfilesDirectory, "*.json"); }
        catch (DirectoryNotFoundException) { return []; }
    }

    private static bool SameName(string? first, string? second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private string? FindProfilePath(string name) => ProfileFiles()
        .FirstOrDefault(path => SameName(Path.GetFileNameWithoutExtension(path), name));

    private string ExistingProfilePath(string name) => FindProfilePath(name) ??
        throw new FileNotFoundException($"Profile '{name}' does not exist.", ProfilePath(name));

    private List<StoredProfile> ReadStoredProfiles()
    {
        var profiles = new List<StoredProfile>();
        foreach (var file in ProfileFiles())
        {
            try { profiles.Add(ReadStoredProfile(file)); }
            catch (Exception)
            {
                // A profile being edited may be temporarily unreadable. Other profiles are still usable.
            }
        }
        return profiles.OrderByDescending(profile => profile.LastWriteUtc).ToList();
    }

    private StoredProfile? FindActiveProfile(IReadOnlyList<StoredProfile> profiles)
    {
        var activeName = Settings.ActiveProfile;
        var active = profiles.FirstOrDefault(profile => SameName(profile.Profile.Name, activeName));
        if (active is not null)
        {
            return active;
        }

        if (_activeProfile is not null && FindProfilePath(activeName) is not null)
        {
            return _activeProfile; // Keep the selection while an external editor saves the file.
        }

        // Explorer changes the filename without touching the embedded name. Keep the selection if there is one match.
        var previousName = _activeProfile?.EmbeddedName ?? activeName;
        var matches = profiles.Where(profile => SameName(profile.EmbeddedName, previousName)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : profiles.FirstOrDefault();
    }

    private void PersistSelection(StoredProfile? profile)
    {
        var previous = Settings.ActiveProfile;
        Settings.ActiveProfile = profile?.Profile.Name ?? string.Empty;
        try { WriteJson(SettingsPath(), Settings); }
        catch
        {
            Settings.ActiveProfile = previous;
            throw;
        }
        _activeProfile = profile;
    }

    private void SaveProfileCore(Profile profile, bool overwrite, bool requireExisting = false)
    {
        var path = requireExisting ? ExistingProfilePath(profile.Name)
            : (overwrite ? FindProfilePath(profile.Name) : null) ?? ProfilePath(profile.Name);
        profile.Name = Path.GetFileNameWithoutExtension(path);
        if (!overwrite)
        {
            EnsureNameAvailable(profile.Name);
        }
        profile.ModifiedUtc = DateTime.UtcNow;

        var toStore = profile.DeepClone();
        foreach (var ssh in toStore.AllSshSettings())
        {
            ssh.Password = _protector.Protect(ssh.Password);
            ssh.PrivateKeyPassphrase = _protector.Protect(ssh.PrivateKeyPassphrase);
        }

        WriteJson(path, toStore, overwrite, requireExisting);
        if (SameName(_activeProfile?.Profile.Name, profile.Name))
        {
            _activeProfile = new StoredProfile(profile.DeepClone(), profile.Name, File.GetLastWriteTimeUtc(path));
        }
    }

    private static string RequireName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("Enter a profile name.");
        }

        var end = name.Length;
        while (end > 0 && (name[end - 1] == '.' || char.IsWhiteSpace(name[end - 1])))
        {
            end--;
        }

        return end > 0 ? SanitizeName(name[..end]) : throw new InvalidOperationException("Enter a profile name.");
    }

    private void EnsureNameAvailable(string name)
    {
        if (FindProfilePath(name) is not null)
        {
            throw new InvalidOperationException($"A profile named '{name}' already exists.");
        }
    }

    private void EnsureInitialized()
    {
        if (!_initialized)
        {
            throw new InvalidOperationException("ConfigurationService.Initialize must be called first.");
        }
    }

    private static string SanitizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return DefaultProfileName;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars).Trim().TrimEnd('.').TrimEnd();
        if (System.Text.RegularExpressions.Regex.IsMatch(result.Split('.')[0],
            @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            result = "_" + result;
        }
        return result.Length == 0 ? DefaultProfileName : result;
    }

    private string MakeUniqueName(string name)
    {
        var baseName = SanitizeName(name);
        var candidate = baseName;
        var counter = 2;
        while (FindProfilePath(candidate) is not null)
        {
            candidate = $"{baseName} ({counter++})";
        }

        return candidate;
    }

    private Profile ReadProfileFile(string path) => ReadProfile(ReadProfileJson(path));

    private StoredProfile ReadStoredProfile(string path)
    {
        var lastWriteUtc = File.GetLastWriteTimeUtc(path);
        var data = ReadProfileJson(path);
        var profile = ReadProfile(data);
        var embeddedName = data["name"]?.GetValue<string>();
        profile.Name = Path.GetFileNameWithoutExtension(path);
        return new StoredProfile(profile, embeddedName, lastWriteUtc);
    }

    private static JsonObject ReadProfileJson(string path)
    {
        var json = JsonNode.Parse(File.ReadAllText(path), new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return json as JsonObject ?? throw new InvalidDataException($"Profile file '{path}' must contain a JSON object.");
    }

    private Profile ReadProfile(JsonObject data)
    {
        MigrateLegacyProfile(data);
        var profile = data.Deserialize<Profile>(JsonOptions())!;

        profile.Dnstt ??= new();
        profile.ResolverList ??= new();
        profile.ResolverList.Addresses ??= [];
        profile.Ssh ??= new();
        profile.Ports ??= new();
        profile.LoadBalancer ??= new();
        profile.Timeouts ??= new();
        profile.Network ??= new();
        profile.Network.TunnelDnsServers ??= new();
        profile.Network.SplitRoutes ??= new();
        profile.HevSocks5Tunnel ??= new();
        profile.CloneOverrides ??= new();
        if (profile.CloneOverrides.Values.Any(settings => settings is null))
        {
            throw new InvalidDataException("Clone overrides must be JSON objects.");
        }

        foreach (var ssh in profile.AllSshSettings())
        {
            ssh.Password = _protector.Unprotect(ssh.Password);
            ssh.PrivateKeyPassphrase = _protector.Unprotect(ssh.PrivateKeyPassphrase);
        }
        profile.CloneCount = CloneLimits.Clamp(profile.CloneCount);
        return profile;
    }

    private static void MigrateLegacyProfile(JsonObject profile)
    {
        // An encrypted DNS endpoint is not necessarily a UDP resolver, even if it looks like host:port.
        ClearLegacyResolver(profile["dnstt"], "resolverType", "resolverAddress");
        if (profile["resolverList"] is JsonObject list && HasUnsupportedTransport(list, "type"))
        {
            list["addresses"] = new JsonArray();
        }

        if (profile["cloneOverrides"] is JsonObject overrides)
        {
            foreach (var (_, value) in overrides)
            {
                if (value is JsonObject clone)
                {
                    ClearLegacyResolver(clone["dnstt"], "resolverType", "resolverAddress");
                    ClearLegacyResolver(clone["resolver"], "type", "address");
                }
            }
        }

        if (!profile.ContainsKey("hevSocks5Tunnel") && profile["tun2socks"] is JsonObject previous)
        {
            var level = previous["logLevel"]?.ToString();
            if (level is "debug" or "info" or "warn" or "error" or "silent")
            {
                profile["hevSocks5Tunnel"] = new JsonObject { ["logLevel"] = level == "silent" ? "error" : level };
            }
        }
    }

    private static void ClearLegacyResolver(JsonNode? settings, string typeProperty, string addressProperty)
    {
        if (settings is JsonObject data && HasUnsupportedTransport(data, typeProperty))
        {
            data[addressProperty] = string.Empty;
        }
    }

    private static bool HasUnsupportedTransport(JsonObject data, string property) =>
        data[property]?.ToString().Trim() is { } type && !type.Equals("udp", StringComparison.OrdinalIgnoreCase) &&
        !(int.TryParse(type, out var number) && number == 0);

    private static string TemporaryPath(string path) => path + "." + Guid.NewGuid().ToString("N") + ".tmp";

    private static void DeleteRenameBackup(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temporary backup is outside the profile list.
        }
    }

    private static void WriteJson<T>(string path, T value, bool overwrite = true, bool requireExisting = false)
    {
        var tempPath = TemporaryPath(path);
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(value, JsonOptions()));
            if (requireExisting)
            {
                File.Replace(tempPath, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tempPath, path, overwrite);
            }
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    private AppSettings? LoadSettings()
    {
        var path = SettingsPath();
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions());
            if (settings is not null)
            {
                settings.Appearance ??= new();
            }

            return settings;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static JsonSerializerOptions JsonOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
