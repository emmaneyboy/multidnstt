using System.Collections.ObjectModel;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;

namespace MultiDnstt.App.ViewModels;

/// <summary>DNS resolver diagnostics: inspect the resolver settings and run lookups from this machine.</summary>
public sealed class DnsResolverViewModel : ViewModelBase
{
    private readonly IConfigurationService _configuration;
    private readonly ILogService _log;

    private string _query = "example.com";
    private bool _running;

    public DnsResolverViewModel(IConfigurationService configuration, ILogService log)
    {
        _configuration = configuration;
        _log = log;
        LookupCommand = new AsyncRelayCommand(LookupAsync, () => !_running && !string.IsNullOrWhiteSpace(Query));
    }

    public ObservableCollection<string> Results { get; } = new();

    public string Query
    {
        get => _query;
        set
        {
            if (Set(ref _query, value))
            {
                LookupCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool Running
    {
        get => _running;
        private set
        {
            if (Set(ref _running, value))
            {
                LookupCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public AsyncRelayCommand LookupCommand { get; }

    public string ResolverSummary
    {
        get
        {
            var profile = _configuration.ActiveProfile;
            if (profile is null)
            {
                return "No profile loaded.";
            }

            var d = profile.Dnstt;
            var list = profile.ResolverList;
            var transport = list.Mode == ResolverAssignmentMode.Manual
                ? d.ResolverAddress
                : $"{list.Mode} from {list.Addresses.Length} resolver(s)";
            return $"DNSTT domain: {d.Domain}\nUDP resolver: {transport}\n" +
                   $"Public key: {(string.IsNullOrWhiteSpace(d.PublicKey) ? d.PublicKeyFile : d.PublicKey)}";
        }
    }

    public string UsageHint =>
        "Edit DNSTT resolver settings in Configuration. The lookup on this page uses Windows DNS.";

    public override Task OnActivatedAsync()
    {
        OnPropertyChanged(nameof(ResolverSummary));
        return Task.CompletedTask;
    }

    private async Task LookupAsync()
    {
        Running = true;
        Results.Clear();
        try
        {
            var query = Query.Trim();
            StatusMessage = $"Resolving {query}...";

            var profile = _configuration.ActiveProfile;
            var servers = await System.Net.Dns.GetHostAddressesAsync(query);
            foreach (var address in servers)
            {
                Results.Add($"{address.AddressFamily,-5} {address}");
            }

            if (profile is { ResolverList.Mode: ResolverAssignmentMode.Manual } &&
                ProfileValidator.ResolverError(profile.Dnstt.ResolverAddress) is null)
            {
                Results.Add(string.Empty);
                Results.Add($"configured UDP resolver: {profile.Dnstt.ResolverAddress}");
            }

            if (Results.All(r => string.IsNullOrWhiteSpace(r)))
            {
                Results.Add("No records returned.");
            }

            StatusMessage = $"{Results.Count(r => !string.IsNullOrWhiteSpace(r))} result(s).";
            _log.Info(LogCategories.Network, $"DNS lookup '{query}' -> {Results.Count} line(s).");
        }
        catch (Exception ex)
        {
            Results.Add($"ERROR: {ex.Message}");
            StatusMessage = ex.Message;
        }
        finally
        {
            Running = false;
        }
    }
}
