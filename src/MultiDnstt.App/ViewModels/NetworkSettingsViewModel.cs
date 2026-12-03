using System.Windows;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Network;
using MultiDnstt.Core.Tunnel;

namespace MultiDnstt.App.ViewModels;

/// <summary>Network settings: routing mode, adapter address, DNS, IPv6 policy and split routes.</summary>
public sealed class NetworkSettingsViewModel : ViewModelBase
{
    private readonly IConfigurationService _configuration;
    private readonly INetworkConfigurationService _network;
    private readonly IConnectionManager _connection;

    private NetworkSettings _draft = new();
    private HevSocks5TunnelSettings _hevSocks5Tunnel = new();
    private string _splitRoutesInput = string.Empty;
    private string _dnsInput = string.Empty;
    private string _stateSummary = string.Empty;
    private string? _draftProfileName;

    public NetworkSettingsViewModel(IConfigurationService configuration, INetworkConfigurationService network, IConnectionManager connection)
    {
        _configuration = configuration;
        _network = network;
        _connection = connection;
        LoadDraft();

        SaveCommand = new AsyncRelayCommand(SaveAsync);
        RestoreCommand = new AsyncRelayCommand(RestoreAsync);
        VerifyCommand = new AsyncRelayCommand(VerifyAsync);
    }

    public NetworkSettings Draft
    {
        get => _draft;
        set => Set(ref _draft, value);
    }

    public Array Modes => Enum.GetValues(typeof(TunnelMode));

    public Array Ipv6Modes => Enum.GetValues(typeof(Ipv6Mode));

    public HevSocks5TunnelSettings HevSocks5Tunnel => _hevSocks5Tunnel;

    public IReadOnlyList<string> HevLogLevels { get; } = ["debug", "info", "warn", "error"];

    public string SplitRoutesInput
    {
        get => _splitRoutesInput;
        set => Set(ref _splitRoutesInput, value);
    }

    public string DnsInput
    {
        get => _dnsInput;
        set => Set(ref _dnsInput, value);
    }

    public string StateSummary
    {
        get => _stateSummary;
        set => Set(ref _stateSummary, value);
    }

    public AsyncRelayCommand SaveCommand { get; }

    public AsyncRelayCommand RestoreCommand { get; }

    public AsyncRelayCommand VerifyCommand { get; }

    public override Task OnActivatedAsync()
    {
        LoadDraft();
        RefreshState();
        return Task.CompletedTask;
    }

    private void LoadDraft()
    {
        var profile = _configuration.ActiveProfile;
        _draftProfileName = profile?.Name;
        _draft = profile?.Network ?? new NetworkSettings();
        _hevSocks5Tunnel = profile?.HevSocks5Tunnel ?? new HevSocks5TunnelSettings();
        _splitRoutesInput = string.Join(", ", _draft.SplitRoutes);
        _dnsInput = string.Join(", ", _draft.TunnelDnsServers);
        OnPropertyChanged(nameof(Draft));
        OnPropertyChanged(nameof(HevSocks5Tunnel));
        OnPropertyChanged(nameof(SplitRoutesInput));
        OnPropertyChanged(nameof(DnsInput));
    }

    private async Task SaveAsync()
    {
        var profile = _configuration.ActiveProfile;
        if (profile is null)
        {
            StatusMessage = "Create or select a profile in Profiles.";
            return;
        }

        if (!string.Equals(profile.Name, _draftProfileName, StringComparison.OrdinalIgnoreCase))
        {
            LoadDraft();
            StatusMessage = "The active profile changed. Network settings reloaded.";
            return;
        }

        _draft.SplitRoutes = SplitRoutesInput.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        _draft.TunnelDnsServers = DnsInput.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

        profile.Network = _draft;
        profile.HevSocks5Tunnel = _hevSocks5Tunnel;
        _configuration.UpdateProfile(profile);
        StatusMessage = "Network settings saved. They take effect on the next connect.";
        RefreshState();
        await Task.CompletedTask;
    }

    private async Task RestoreAsync()
    {
        if (!_network.IsApplied && !_network.HasPendingChanges && _connection.ActiveProfileName is null)
        {
            StatusMessage = "No applied network configuration to restore.";
            return;
        }

        var confirm = MessageBox.Show(
            "Disconnect and restore the original Windows routing and DNS configuration now?",
            "Restore network configuration",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await Task.Run(() => _connection.DisconnectAsync(CancellationToken.None));
            StatusMessage = "Disconnected. Original network configuration restored.";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            RefreshState();
        }
    }

    private async Task VerifyAsync()
    {
        try
        {
            var result = await Task.Run(() => _network.VerifyAsync(CancellationToken.None));
            StateSummary = result.Detail;
            StatusMessage = result.Success ? "Verification passed." : "Verification failed.";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    private void RefreshState()
    {
        StateSummary = _network.IsApplied ? $"Routes applied on '{_network.AdapterName}'."
            : _network.HasPendingChanges ? "Windows network recovery is pending. Use Restore network to retry."
            : "No tunnel network configuration is currently applied.";
    }
}
