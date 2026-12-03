using System.Collections.ObjectModel;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Models;
using MultiDnstt.Core.Tunnel;

namespace MultiDnstt.App.ViewModels;

/// <summary>Configuration page: DNSTT transport, SSH credentials and timeouts of the active profile.</summary>
public sealed class ConfigurationViewModel : ViewModelBase
{
    public sealed record CloneTarget(int Id, string Label);

    private const int ProfileDefaults = -1;
    private static readonly string CloneCountError =
        $"Clone count must be a whole number from {CloneLimits.Minimum} to {CloneLimits.Maximum}.";
    private readonly IConfigurationService _configuration;
    private readonly ICloneManager _clones;
    private readonly ILogService _log;
    private readonly IConnectionManager _connection;
    private readonly CancellationTokenSource _lifetime = new();

    private Profile _draft = new();
    private string _cloneCountInput = string.Empty;
    private string _resolverAddressesInput = string.Empty;
    private int _selectedClone = ProfileDefaults;
    private string _passwordInput = string.Empty;
    private string _keyPassphraseInput = string.Empty;
    private string _validationText = string.Empty;
    private string? _serverProfile;

    public ConfigurationViewModel(IConfigurationService configuration, ICloneManager clones, ILogService log, IConnectionManager connection)
    {
        _configuration = configuration;
        _clones = clones;
        _log = log;
        _connection = connection;
        ReloadCommand = new RelayCommand(Reload);
        SaveCommand = new RelayCommand(() => TrySave());
        ValidateCommand = new RelayCommand(Validate);
        ApplyResolverToAllCommand = new RelayCommand(ApplyResolverToAll);
        CopyServerCommand = new RelayCommand(CopyServer, () => EditingClone && ServerProfile is not null);
        SaveAndStartCommand = new AsyncRelayCommand(SaveAndStartAsync, CanStartSelected);
        _connection.StatusChanged += OnConnectionChanged;
        SetDraft(configuration.ActiveProfile?.DeepClone() ?? new Profile());
    }

    public Profile Draft => _draft;

    public ObservableCollection<CloneTarget> CloneTargets { get; } = [new(ProfileDefaults, "Profile defaults")];

    public string CloneCountInput
    {
        get => _cloneCountInput;
        set
        {
            if (!Set(ref _cloneCountInput, value))
            {
                return;
            }

            if (!TryParseCloneCount(out var count))
            {
                ValidationText = CloneCountError;
                return;
            }

            Draft.CloneCount = count;
            if (SelectedClone >= count)
            {
                SelectedClone = ProfileDefaults;
            }

            SyncCloneTargets();
            ValidationText = string.Empty;
        }
    }

    public int SelectedClone
    {
        get => _selectedClone;
        set
        {
            if (_selectedClone == value || value < ProfileDefaults || value >= Draft.CloneCount)
            {
                return;
            }

            if (CanEditSsh)
            {
                ApplyCredentials(SshEditor);
            }

            _selectedClone = value;
            RefreshEditors();
        }
    }

    private CloneSettings? SelectedOverride => Draft.CloneOverrides.GetValueOrDefault(SelectedClone);
    public DnsttSettings DnsttEditor => SelectedOverride?.Dnstt ?? Draft.Dnstt;
    public SshSettings SshEditor => SelectedOverride?.Ssh ?? Draft.Ssh;
    public bool EditingClone => SelectedClone != ProfileDefaults;
    public bool CanEditDnstt => !EditingClone || UseDnsttOverride;
    public bool CanEditSsh => !EditingClone || UseSshOverride;

    public string EditorResolverAddress
    {
        get => SelectedOverride?.Resolver?.Address ?? DnsttEditor.ResolverAddress;
        set => SetResolver(value);
    }

    private void SetResolver(string address)
    {
        if (address == EditorResolverAddress) { return; }
        if (CanEditDnstt)
        {
            DnsttEditor.ResolverAddress = address;
            if (SelectedOverride is { } settings) { settings.Resolver = null; }
        }
        else
        {
            GetOrAddOverride().Resolver = address == Draft.Dnstt.ResolverAddress ? null : new ResolverSettings(address);
            RemoveEmptyOverride();
        }
        OnPropertyChanged(nameof(EditorResolverAddress));
    }

    private void ApplyResolverToAll()
    {
        if (!TryParseCloneCount(out _))
        {
            ValidationText = CloneCountError;
            return;
        }
        var address = EditorResolverAddress;
        if (ProfileValidator.ResolverError(address) is { } error)
        {
            ValidationText = error;
            return;
        }

        Draft.ApplyResolverToAll(address.Trim());
        OnPropertyChanged(nameof(EditorResolverAddress));
        ValidationText = $"Resolver set for all {Draft.CloneCount} clones in this draft. Save the profile to keep it.";
    }

    public Array ResolverAssignmentModes => Enum.GetValues(typeof(ResolverAssignmentMode));

    public ResolverAssignmentMode ResolverAssignment
    {
        get => Draft.ResolverList.Mode;
        set
        {
            if (value == ResolverAssignment) { return; }
            Draft.ResolverList.Mode = value;
            OnPropertyChanged(nameof(ResolverAssignment));
            OnPropertyChanged(nameof(UsesManualResolvers));
            OnPropertyChanged(nameof(UsesResolverList));
        }
    }

    public bool UsesManualResolvers => ResolverAssignment == ResolverAssignmentMode.Manual;
    public bool UsesResolverList => !UsesManualResolvers;

    public string ResolverAddressesInput
    {
        get => _resolverAddressesInput;
        set => Set(ref _resolverAddressesInput, value);
    }

    public IReadOnlyList<string> ServerProfiles { get; private set; } = [];
    public string? ServerProfile
    {
        get => _serverProfile;
        set
        {
            if (Set(ref _serverProfile, value)) { CopyServerCommand.RaiseCanExecuteChanged(); }
        }
    }

    private void CopyServer()
    {
        if (!EditingClone || ServerProfile is not { } name) { return; }
        try
        {
            var source = _configuration.LoadProfile(name);
            Draft.CloneOverrides[SelectedClone] = new CloneSettings { Dnstt = source.Dnstt with { }, Ssh = source.Ssh with { } };
            RefreshEditors();
            ValidationText = $"Copied the DNSTT and SSH defaults from '{name}' to clone #{SelectedClone}. Save to keep these settings.";
        }
        catch (Exception ex) { ValidationText = ex.Message; }
    }

    public bool UseDnsttOverride
    {
        get => SelectedOverride?.Dnstt is not null;
        set
        {
            if (EditingClone && value != UseDnsttOverride)
            {
                var settings = GetOrAddOverride();
                settings.Dnstt = value ? Draft.Dnstt with { } : null;
                RemoveEmptyOverride();
                OnPropertyChanged(nameof(UseDnsttOverride));
                OnPropertyChanged(nameof(DnsttEditor));
                OnPropertyChanged(nameof(CanEditDnstt));
                OnPropertyChanged(nameof(EditorResolverAddress));
            }
        }
    }

    public bool UseSshOverride
    {
        get => SelectedOverride?.Ssh is not null;
        set
        {
            if (EditingClone && value != UseSshOverride)
            {
                GetOrAddOverride().Ssh = value ? Draft.Ssh with { } : null;
                RemoveEmptyOverride();
                ClearCredentials();
                OnPropertyChanged(nameof(UseSshOverride));
                OnPropertyChanged(nameof(SshEditor));
                OnPropertyChanged(nameof(CanEditSsh));
            }
        }
    }

    public Array AuthModes => Enum.GetValues(typeof(SshAuthMode));

    public Array Strategies => Enum.GetValues(typeof(LoadBalancingStrategy));

    /// <summary>Plaintext password input; never persisted as-is (DPAPI protection happens on save).</summary>
    public string PasswordInput
    {
        get => _passwordInput;
        set => Set(ref _passwordInput, value);
    }

    public string KeyPassphraseInput
    {
        get => _keyPassphraseInput;
        set => Set(ref _keyPassphraseInput, value);
    }

    public string ValidationText
    {
        get => _validationText;
        set => Set(ref _validationText, value);
    }

    public RelayCommand ReloadCommand { get; }

    public RelayCommand SaveCommand { get; }

    public RelayCommand ValidateCommand { get; }

    public RelayCommand ApplyResolverToAllCommand { get; }
    public RelayCommand CopyServerCommand { get; }
    public AsyncRelayCommand SaveAndStartCommand { get; }

    public override Task OnActivatedAsync()
    {
        Reload();
        return Task.CompletedTask;
    }

    private void Reload()
    {
        var active = _configuration.ActiveProfile;
        SetDraft(active ?? new Profile());
        var previous = ServerProfile;
        ServerProfiles = _configuration.ListProfiles().Select(p => p.Name)
            .Where(name => !string.Equals(name, active?.Name, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        OnPropertyChanged(nameof(ServerProfiles));
        ServerProfile = ServerProfiles.Contains(previous) ? previous : ServerProfiles.FirstOrDefault();
        ValidationText = string.Empty;
        StatusMessage = active is null ? "Create or select a profile in Profiles." : $"Editing profile '{active.Name}'.";
    }

    private void SetDraft(Profile profile)
    {
        if (SelectedClone >= profile.CloneCount || !string.Equals(Draft.Name, profile.Name, StringComparison.OrdinalIgnoreCase))
        {
            _selectedClone = ProfileDefaults;
        }

        _draft = profile;
        _cloneCountInput = profile.CloneCount.ToString();
        ResolverAddressesInput = string.Join(Environment.NewLine, profile.ResolverList.Addresses);
        RefreshEditors();
        SyncCloneTargets();
        OnPropertyChanged(nameof(Draft));
        OnPropertyChanged(nameof(CloneCountInput));
        OnPropertyChanged(nameof(ResolverAssignment));
        OnPropertyChanged(nameof(UsesManualResolvers));
        OnPropertyChanged(nameof(UsesResolverList));
    }

    private bool TryParseCloneCount(out int count) =>
        int.TryParse(CloneCountInput, out count) && count is >= CloneLimits.Minimum and <= CloneLimits.Maximum;

    private void SyncCloneTargets()
    {
        var count = CloneLimits.Clamp(Draft.CloneCount);
        while (CloneTargets.Count > count + 1)
        {
            CloneTargets.RemoveAt(CloneTargets.Count - 1);
        }

        for (var id = CloneTargets.Count - 1; id < count; id++)
        {
            CloneTargets.Add(new CloneTarget(id, $"Clone #{id}"));
        }
    }

    private void Validate()
    {
        if (DraftWithCredentials() is not { } profile)
        {
            return;
        }

        var result = _configuration.Validate(profile);
        ValidationText = result.IsValid
            ? "Configuration is valid."
            : "Problems: " + string.Join(" ", result.Errors);
    }

    private bool TrySave()
    {
        try
        {
            if (!string.Equals(_configuration.ActiveProfile?.Name, Draft.Name, StringComparison.OrdinalIgnoreCase))
            {
                ValidationText = "The active profile changed. Reload to edit the current profile.";
                return false;
            }

            if (DraftWithCredentials() is not { } profile)
            {
                return false;
            }

            _configuration.UpdateProfile(profile);
            _clones.Configure(profile);
            SetDraft(profile);
            var result = _configuration.Validate(profile);
            ValidationText = result.IsValid
                ? "Saved. Start the selected clone to use its DNSTT and SSH edits. Connection-wide settings apply on the next connect."
                : "Saved as a draft. Before connecting: " + string.Join(" ", result.Errors);
            StatusMessage = $"Profile '{Draft.Name}' saved.";
            _log.Info(LogCategories.Config, $"Profile '{Draft.Name}' saved from the Configuration page.");
            return true;
        }
        catch (Exception ex)
        {
            ValidationText = ex.Message;
            StatusMessage = ex.Message;
            return false;
        }
    }

    private bool CanStartSelected() => EditingClone && SelectedClone < _clones.CloneCount &&
        string.Equals(_connection.ActiveProfileName, Draft.Name, StringComparison.OrdinalIgnoreCase) &&
        _connection.State is not (ConnectionState.Starting or ConnectionState.Stopping);

    private async Task SaveAndStartAsync()
    {
        var id = SelectedClone;
        var name = Draft.Name;
        if (!CanStartSelected() || !TrySave()) { return; }
        IsBusy = true;
        try
        {
            await _clones.StartCloneAsync(id, _lifetime.Token, name);
            ValidationText = $"Clone #{id} is using the saved settings. See Clone Manager for its connection status.";
        }
        catch (Exception ex) { ValidationText = $"Saved. Could not start clone #{id}: {ex.Message}"; }
        finally { IsBusy = false; }
    }

    private void OnConnectionChanged(object? sender, EventArgs e) =>
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(SaveAndStartCommand.RaiseCanExecuteChanged);

    private Profile? DraftWithCredentials()
    {
        if (!TryParseCloneCount(out _))
        {
            ValidationText = CloneCountError;
            return null;
        }

        var profile = Draft.DeepClone();
        profile.ResolverList.Addresses = ResolverAddressesInput.Split(['\r', '\n', ','],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (CanEditSsh)
        {
            ApplyCredentials(profile.CloneOverrides.GetValueOrDefault(SelectedClone)?.Ssh ?? profile.Ssh);
        }

        return profile;
    }

    private void ApplyCredentials(SshSettings settings)
    {
        if (!string.IsNullOrEmpty(PasswordInput))
        {
            settings.Password = PasswordInput;
        }

        if (!string.IsNullOrEmpty(KeyPassphraseInput))
        {
            settings.PrivateKeyPassphrase = KeyPassphraseInput;
        }
    }

    private CloneSettings GetOrAddOverride()
    {
        if (SelectedOverride is { } settings)
        {
            return settings;
        }

        return Draft.CloneOverrides[SelectedClone] = new CloneSettings();
    }

    private void RemoveEmptyOverride()
    {
        if (SelectedOverride is { Dnstt: null, Ssh: null, Resolver: null })
        {
            Draft.CloneOverrides.Remove(SelectedClone);
        }
    }

    private void ClearCredentials()
    {
        PasswordInput = string.Empty;
        KeyPassphraseInput = string.Empty;
    }

    private void RefreshEditors()
    {
        ClearCredentials();
        OnPropertyChanged(nameof(SelectedClone));
        OnPropertyChanged(nameof(EditingClone));
        OnPropertyChanged(nameof(UseDnsttOverride));
        OnPropertyChanged(nameof(UseSshOverride));
        OnPropertyChanged(nameof(CanEditDnstt));
        OnPropertyChanged(nameof(CanEditSsh));
        OnPropertyChanged(nameof(DnsttEditor));
        OnPropertyChanged(nameof(SshEditor));
        OnPropertyChanged(nameof(EditorResolverAddress));
        CopyServerCommand.RaiseCanExecuteChanged();
        SaveAndStartCommand.RaiseCanExecuteChanged();
    }

    public override void Dispose()
    {
        _connection.StatusChanged -= OnConnectionChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
