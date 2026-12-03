using System.Collections.ObjectModel;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Proxy;

namespace MultiDnstt.App.ViewModels;

/// <summary>Load balancer page: endpoints, live sessions, strategy and counters.</summary>
public sealed class LoadBalancerViewModel : ViewModelBase
{
    private readonly ISocksLoadBalancer _loadBalancer;
    private readonly IConfigurationService _configuration;
    private readonly System.Windows.Threading.DispatcherTimer _timer;

    private LoadBalancingStrategy _strategy = LoadBalancingStrategy.RoundRobin;
    private string? _strategyProfileName;

    public LoadBalancerViewModel(ISocksLoadBalancer loadBalancer, IConfigurationService configuration)
    {
        _loadBalancer = loadBalancer;
        _configuration = configuration;

        SetStrategyCommand = new RelayCommand(SetStrategy);
        _loadBalancer.StatsChanged += OnStatsChanged;

        _timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Refresh();
    }

    public ObservableCollection<BalancerEndpoint> Endpoints { get; } = new();

    public ObservableCollection<LoadBalancerSession> Sessions { get; } = new();

    public Array Strategies => Enum.GetValues(typeof(LoadBalancingStrategy));

    public LoadBalancingStrategy Strategy
    {
        get => _strategy;
        set => Set(ref _strategy, value);
    }

    public string ListenAddress => $"127.0.0.1:{_loadBalancer.ListenPort}";

    public string StatsLine => $"Accepted: {_loadBalancer.TotalAccepted}   Rejected: {_loadBalancer.TotalRejected}   " +
                               $"Active: {_loadBalancer.ActiveSessions}   Endpoints: {_loadBalancer.Endpoints.Count}   " +
                               $"Strategy: {_loadBalancer.StrategyName}";

    public bool IsRunning => _loadBalancer.IsRunning;

    public RelayCommand SetStrategyCommand { get; }

    public override Task OnActivatedAsync()
    {
        var profile = _configuration.ActiveProfile;
        _strategyProfileName = profile?.Name;
        Strategy = profile?.LoadBalancer.Strategy ?? LoadBalancingStrategy.RoundRobin;
        _timer.Start();
        Refresh();
        return Task.CompletedTask;
    }

    private void SetStrategy()
    {
        var profile = _configuration.ActiveProfile;
        if (profile is null)
        {
            StatusMessage = "Create or select a profile in Profiles.";
            return;
        }

        if (!string.Equals(profile.Name, _strategyProfileName, StringComparison.OrdinalIgnoreCase))
        {
            _strategyProfileName = profile.Name;
            Strategy = profile.LoadBalancer.Strategy;
            StatusMessage = "The active profile changed. Load balancing strategy reloaded.";
            return;
        }

        profile.LoadBalancer.Strategy = Strategy;
        _configuration.UpdateProfile(profile);
        StatusMessage = $"Strategy set to {Strategy}. Applied from the next session start.";
        OnPropertyChanged(nameof(StatsLine));
    }

    private void OnStatsChanged(object? sender, EventArgs e) =>
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(Refresh);

    private void Refresh()
    {
        Sync(Endpoints, _loadBalancer.Endpoints.OrderBy(e => e.CloneId).ToList());
        Sync(Sessions, _loadBalancer.Sessions.Take(200).ToList());

        foreach (var endpoint in Endpoints)
        {
            endpoint.RefreshDisplay();
        }

        foreach (var session in Sessions)
        {
            session.RefreshDisplay();
        }

        OnPropertyChanged(nameof(StatsLine));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(ListenAddress));
    }

    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
    {
        for (var i = 0; i < source.Count; i++)
        {
            if (i < target.Count)
            {
                if (!ReferenceEquals(target[i], source[i]))
                {
                    target[i] = source[i];
                }
            }
            else
            {
                target.Add(source[i]);
            }
        }

        while (target.Count > source.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    public override void Dispose()
    {
        _timer.Stop();
        _loadBalancer.StatsChanged -= OnStatsChanged;
    }
}
