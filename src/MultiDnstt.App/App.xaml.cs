using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MultiDnstt.App.Theming;
using MultiDnstt.App.ViewModels;
using MultiDnstt.App.Views;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Network;
using MultiDnstt.Core.Proxy;
using MultiDnstt.Core.Services;
using MultiDnstt.Core.Tunnel;
using Serilog;

namespace MultiDnstt.App;

/// <summary>
/// Composition root: builds the generic host, registers every service in DI and starts the shell.
/// </summary>
public partial class App : Application
{
    private IHost? _host;
    private Mutex? _instance;
    private bool _closing;
    private bool _cleanupFinished;

    public static IServiceProvider Services { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;

        ILogService? log = null;
        try
        {
            _instance = new Mutex(false, @"Global\MultiDnstt.Desktop", out var firstInstance);
            if (!firstInstance)
            {
                MessageBox.Show("MultiDnstt is already running on this computer.", "MultiDnstt");
                Shutdown();
                return;
            }

            _host = Host.CreateDefaultBuilder()
                .UseSerilog((_, config) => config.MinimumLevel.Debug())
                .ConfigureServices(ConfigureServices)
                .Build();

            Services = _host.Services;

            var configuration = Services.GetRequiredService<IConfigurationService>();
            configuration.Initialize();

            log = Services.GetRequiredService<ILogService>();
            log.MinimumLevel = configuration.Settings.ShowDebugLogs ? LogLevel.Debug : LogLevel.Info;
            log.Info(LogCategories.App,
                $"MultiDnstt starting. Config: {configuration.RootDirectory}, " +
                $"profile: {configuration.ActiveProfile?.Name ?? "none"}, " +
                $"clones: {configuration.ActiveProfile?.CloneCount ?? 0}");

            var network = Services.GetRequiredService<INetworkConfigurationService>();
            string? recoveryError = null;
            try
            {
                await Task.Run(() => network.RestoreIfPendingAsync(CancellationToken.None));
            }
            catch (Exception ex)
            {
                recoveryError = "Windows network recovery failed. Retry from Network Settings → Restore network. " + ex.Message;
                log.Error(LogCategories.Network, recoveryError, ex);
            }

            await _host.StartAsync();

            Services.GetRequiredService<ThemeService>();

            // Pages are created eagerly so navigation never pays a construction cost.
            var shell = Services.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow { DataContext = shell };
            MainWindow = window;
            window.Closing += OnWindowClosing;
            window.Show();

            if (recoveryError is not null)
            {
                shell.StatusMessage = recoveryError;
                MessageBox.Show(window, recoveryError, "Network recovery", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else if (configuration.Settings.AutoConnectOnStart && shell.ConnectCommand.CanExecute(null))
            {
                shell.ConnectCommand.Execute(null);
            }
        }
        catch (Exception ex)
        {
            log?.Error(LogCategories.App, "Startup failed.", ex);
            MessageBox.Show(
                $"MultiDnstt failed to start:{Environment.NewLine}{Environment.NewLine}{ex}",
                "Startup error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static void ConfigureServices(HostBuilderContext context, IServiceCollection services)
    {
        // Configuration & logging
        services.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        services.AddSingleton<IConfigurationService, ConfigurationService>();
        services.AddSingleton<ILogService, LogService>();
        services.AddSingleton<ThemeService>();

        // Building blocks
        services.AddSingleton<IBinaryLocator, BinaryLocator>();
        services.AddSingleton<ChildProcessLifetime>();
        services.AddSingleton<IProcessRunner, ProcessRunner>();

        // Tunnel components
        services.AddSingleton<IDnsttService, DnsttService>();
        services.AddSingleton<ISshSessionService, SshSessionService>();
        services.AddSingleton<ICloneManager, CloneManager>();
        services.AddSingleton<ISocksLoadBalancer, SocksLoadBalancer>();
        services.AddSingleton<IHealthMonitor, HealthMonitor>();
        services.AddSingleton<IWintunService, WintunService>();
        services.AddSingleton<IHevSocks5TunnelService, HevSocks5TunnelService>();
        services.AddSingleton<INetworkConfigurationService, NetworkConfigurationService>();
        services.AddSingleton<IConnectionManager, ConnectionManager>();

        // View models (one instance per page for the app lifetime)
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<ConfigurationViewModel>();
        services.AddSingleton<CloneManagerViewModel>();
        services.AddSingleton<LoadBalancerViewModel>();
        services.AddSingleton<DnsResolverViewModel>();
        services.AddSingleton<NetworkSettingsViewModel>();
        services.AddSingleton<ProfilesViewModel>();
        services.AddSingleton<LogsViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<AboutViewModel>();
        services.AddSingleton<MainWindowViewModel>();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Services?.GetService<ILogService>()?.Error(LogCategories.App, $"Unhandled: {e.Exception.Message}", e.Exception);
        e.Handled = true;
        MessageBox.Show(e.Exception.Message, "Unexpected error", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            Services?.GetService<ILogService>()?.Error(LogCategories.App, $"Fatal: {ex.Message}", ex);
        }
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_cleanupFinished)
        {
            return;
        }

        e.Cancel = true;
        if (_closing || sender is not Window window)
        {
            return;
        }

        _closing = true;
        window.IsEnabled = false;
        if (window.DataContext is MainWindowViewModel shell)
        {
            shell.CancelPendingOperations();
        }

        try
        {
            await Task.Run(DisconnectAsync);
        }
        catch (Exception ex)
        {
            Services.GetRequiredService<ILogService>().Error(LogCategories.App, "Cleanup on exit failed.", ex);
            MessageBox.Show($"Windows cleanup failed. Open MultiDnstt again to retry network recovery.\n\n{ex.Message}",
                "Network recovery", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // Closing may have completed synchronously; let the original Closing event return first.
        _cleanupFinished = true;
        await Dispatcher.InvokeAsync(window.Close);
    }

    private Task DisconnectAsync() => Services.GetRequiredService<IConnectionManager>().DisconnectAsync(CancellationToken.None);

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_host is { } host)
            {
                try
                {
                    // Windows session shutdown can bypass the window's Closing event.
                    if (!_cleanupFinished && MainWindow is not null)
                    {
                        Task.Run(DisconnectAsync).GetAwaiter().GetResult();
                    }
                }
                catch (Exception ex)
                {
                    host.Services.GetService<ILogService>()?.Error(LogCategories.App, "Cleanup on exit failed.", ex);
                }

                try { Task.Run(() => host.StopAsync(TimeSpan.FromSeconds(10))).GetAwaiter().GetResult(); }
                finally { host.Dispose(); }
            }
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
            DispatcherUnhandledException -= OnDispatcherUnhandledException;
            _instance?.Dispose();
            base.OnExit(e);
        }
    }
}
