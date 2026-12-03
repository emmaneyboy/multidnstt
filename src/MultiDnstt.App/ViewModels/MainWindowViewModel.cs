using System.Collections.ObjectModel;
using System.Windows;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Models;
using MultiDnstt.Core.Tunnel;

namespace MultiDnstt.App.ViewModels;

public sealed class NavItem : ObservableObject
{
    private bool _isSelected;

    public NavItem(string key, string title, string glyph)
    {
        Key = key;
        Title = title;
        Glyph = glyph;
    }

    public string Key { get; }

    public string Title { get; }

    public string Glyph { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>Application shell: navigation, global connection status and connect/disconnect.</summary>
public sealed class MainWindowViewModel : ViewModelBase
{
    private readonly IConnectionManager _connection;
    private readonly ICloneManager _clones;
    private readonly IConfigurationService _configuration;
    private readonly ILogService _log;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, ViewModelBase> _pages = new();

    private ViewModelBase _currentPage;
    private NavItem _selectedNav;
    private ConnectionStatusSnapshot _status = new();
    private string _stateText = "Stopped";
    private string _stateGlyph = "⏸";
    private bool _isConnected;
    private bool _isWorking;
    private bool _connecting;
    private bool _disconnecting;

    public MainWindowViewModel(
        IConnectionManager connection,
        ICloneManager clones,
        IConfigurationService configuration,
        ILogService log,
        DashboardViewModel dashboard,
        ConfigurationViewModel configurationPage,
        CloneManagerViewModel cloneManager,
        LoadBalancerViewModel loadBalancer,
        DnsResolverViewModel dnsResolver,
        NetworkSettingsViewModel networkSettings,
        ProfilesViewModel profiles,
        LogsViewModel logs,
        SettingsViewModel settings,
        AboutViewModel about)
    {
        _connection = connection;
        _clones = clones;
        _configuration = configuration;
        _log = log;

        _pages["dashboard"] = dashboard;
        _pages["configuration"] = configurationPage;
        _pages["clones"] = cloneManager;
        _pages["balancer"] = loadBalancer;
        _pages["resolver"] = dnsResolver;
        _pages["network"] = networkSettings;
        _pages["profiles"] = profiles;
        _pages["logs"] = logs;
        _pages["settings"] = settings;
        _pages["about"] = about;

        NavItems = new ObservableCollection<NavItem>
        {
            new("dashboard", "Dashboard", "\uE80F"),
            new("configuration", "Configuration", "\uE8B7"),
            new("clones", "Clone Manager", "\uE7F4"),
            new("balancer", "Load Balancer", "\uE80E"),
            new("resolver", "DNS Resolver", "\uE900"),
            new("network", "Network Settings", "\uE968"),
            new("profiles", "Profiles", "\uE8F1"),
            new("logs", "Logs", "\uE8A1"),
            new("settings", "Settings", "\uE713"),
            new("about", "About", "\uE946"),
        };

        _selectedNav = NavItems[0];
        _selectedNav.IsSelected = true;
        _currentPage = _pages[_selectedNav.Key];

        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => _connection.ActiveProfileName is null && !IsWorking);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => !_disconnecting &&
            (_connection.ActiveProfileName is not null || _connecting || _connection.State.IsFailure()));
        NavigateCommand = new RelayCommand(Navigate);

        _connection.StatusChanged += OnStatusChanged;
        _clones.ClonesChanged += OnClonesChanged;

        UpdateState();
        _ = dashboard.OnActivatedAsync();
        _ = RefreshLoopAsync();
    }

    public ObservableCollection<NavItem> NavItems { get; }

    public AsyncRelayCommand ConnectCommand { get; }

    public AsyncRelayCommand DisconnectCommand { get; }

    public RelayCommand NavigateCommand { get; }

    public ViewModelBase CurrentPage
    {
        get => _currentPage;
        private set => Set(ref _currentPage, value);
    }

    public NavItem SelectedNav
    {
        get => _selectedNav;
        set
        {
            if (Set(ref _selectedNav, value) && value is not null)
            {
                foreach (var item in NavItems)
                {
                    item.IsSelected = ReferenceEquals(item, value);
                }

                if (_pages.TryGetValue(value.Key, out var page))
                {
                    CurrentPage = page;
                    _ = page.OnActivatedAsync();
                }
            }
        }
    }

    public string StateText
    {
        get => _stateText;
        private set => Set(ref _stateText, value);
    }

    public string StateGlyph
    {
        get => _stateGlyph;
        private set => Set(ref _stateGlyph, value);
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (Set(ref _isConnected, value))
            {
                ConnectCommand.RaiseCanExecuteChanged();
                DisconnectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsWorking
    {
        get => _isWorking;
        private set
        {
            if (Set(ref _isWorking, value))
            {
                OnPropertyChanged(nameof(IsNotWorking));
                ConnectCommand.RaiseCanExecuteChanged();
                DisconnectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsNotWorking => !IsWorking;

    public ConnectionStatusSnapshot Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public string ProfileName => _connection.ActiveProfileName ?? _configuration.ActiveProfile?.Name ?? "No profile";

    private async Task ConnectAsync()
    {
        _connecting = true;
        IsWorking = true;
        try
        {
        var error = await _connection.ConnectAsync(_lifetime.Token);
            if (_disconnecting || _lifetime.IsCancellationRequested)
            {
                return;
            }

            if (error is not null)
            {
                StatusMessage = error;
                MessageBox.Show(error, "Connection failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else
            {
                StatusMessage = "Clone workers started.";
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            MessageBox.Show(ex.Message, "Connection failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _connecting = false;
            IsWorking = _disconnecting;
            UpdateState();
        }
    }

    private async Task DisconnectAsync()
    {
        _disconnecting = true;
        IsWorking = true;
        try
        {
            await Task.Run(() => _connection.DisconnectAsync(_lifetime.Token));
            StatusMessage = "Disconnected. Original network configuration restored.";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            _log.Error(LogCategories.Connection, $"Disconnect failed: {ex.Message}", ex);
        }
        finally
        {
            _disconnecting = false;
            IsWorking = _connecting;
            UpdateState();
        }
    }

    private void Navigate(object? parameter)
    {
        if (parameter is string key && _pages.ContainsKey(key))
        {
            SelectedNav = NavItems.First(n => n.Key == key);
        }
    }

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.InvokeAsync(UpdateState);
    }

    private void OnClonesChanged(object? sender, EventArgs e) =>
        Application.Current?.Dispatcher.InvokeAsync(UpdateState);

    private void UpdateState()
    {
        Status = _connection.GetStatus();
        StateText = Status.State.ToDisplayString();
        StateGlyph = Status.State switch
        {
            ConnectionState.Connected => "\uE73E",
            ConnectionState.Stopped => "\uE71A",
            ConnectionState.Stopping => "\uE711",
            _ => "\uE896",
        };
        IsConnected = _connection.IsConnected;
        ConnectCommand.RaiseCanExecuteChanged();
        DisconnectCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(ProfileName));
    }

    private async Task RefreshLoopAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1500, _lifetime.Token);
                UpdateState();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Debug(LogCategories.Connection, $"Refresh loop: {ex.Message}");
            }
        }
    }

    internal void CancelPendingOperations() => _lifetime.Cancel();

    public override void Dispose()
    {
        CancelPendingOperations();
        _connection.StatusChanged -= OnStatusChanged;
        _clones.ClonesChanged -= OnClonesChanged;
        _lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
