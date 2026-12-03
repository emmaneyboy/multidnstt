using System.Diagnostics;
using System.IO;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Services;

namespace MultiDnstt.App.ViewModels;

/// <summary>Application settings (settings.json): appearance, paths, startup behaviour and log retention.</summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private readonly IConfigurationService _configuration;
    private readonly IBinaryLocator _binaries;
    private readonly ILogService _log;

    private AppSettings _draft;
    private AppearanceViewModel _appearance;
    private string _binariesStatus = string.Empty;

    public SettingsViewModel(IConfigurationService configuration, IBinaryLocator binaries, ILogService log)
    {
        _configuration = configuration;
        _binaries = binaries;
        _log = log;
        _draft = Copy(configuration.Settings);
        _appearance = new(configuration.Settings.Appearance);

        SaveCommand = new AsyncRelayCommand(SaveAsync);
        ResetCommand = new RelayCommand(RefreshDraft);
        RestoreAppearanceCommand = new RelayCommand(() => Appearance = new(new AppearanceSettings()));
        OpenConfigFolderCommand = new RelayCommand(OpenConfigFolder);
        DetectBinariesCommand = new RelayCommand(DetectBinaries);
    }

    public AppSettings Draft
    {
        get => _draft;
        private set => Set(ref _draft, value);
    }

    public AppearanceViewModel Appearance
    {
        get => _appearance;
        private set => Set(ref _appearance, value);
    }

    public string BinariesStatus
    {
        get => _binariesStatus;
        private set => Set(ref _binariesStatus, value);
    }

    public string RootDirectory => _configuration.RootDirectory;

    public string LogDirectory => _configuration.LogDirectory;

    public string ProfilesDirectory => _configuration.ProfilesDirectory;

    public AsyncRelayCommand SaveCommand { get; }

    public RelayCommand ResetCommand { get; }

    public RelayCommand RestoreAppearanceCommand { get; }

    public RelayCommand OpenConfigFolderCommand { get; }

    public RelayCommand DetectBinariesCommand { get; }

    public override Task OnActivatedAsync()
    {
        RefreshDraft();
        DetectBinaries();
        return Task.CompletedTask;
    }

    private void RefreshDraft()
    {
        Draft = Copy(_configuration.Settings);
        Appearance = new(_configuration.Settings.Appearance);
        StatusMessage = string.Empty;
        OnPropertyChanged(nameof(RootDirectory));
        OnPropertyChanged(nameof(LogDirectory));
        OnPropertyChanged(nameof(ProfilesDirectory));
    }

    private Task SaveAsync()
    {
        StatusMessage = string.Empty;
        if (Appearance.GetSettings() is not { } appearance)
        {
            return Task.CompletedTask;
        }

        var previousPath = _configuration.Settings.BinariesPath;
        var settings = Copy(Draft);
        settings.Appearance = appearance;
        settings.BinariesPath = settings.BinariesPath?.Trim() ?? string.Empty;
        settings.LogRetentionDays = Math.Clamp(settings.LogRetentionDays, 1, 90);
        settings.MaxLogEntries = Math.Clamp(settings.MaxLogEntries, 500, 50000);
        _configuration.SaveSettings(settings);
        _log.MinimumLevel = settings.ShowDebugLogs ? LogLevel.Debug : LogLevel.Info;
        RefreshDraft();
        StatusMessage = string.Equals(previousPath, settings.BinariesPath, StringComparison.OrdinalIgnoreCase)
            ? "Settings saved." : "Settings saved. Restart MultiDnstt to use the new binaries folder.";
        return Task.CompletedTask;
    }

    private void DetectBinaries()
    {
        var report = new List<string>();
        foreach (var kind in Enum.GetValues<BinaryKind>())
        {
            try
            {
                var path = _binaries.Resolve(kind);
                report.Add($"{kind}: OK ({path})");
            }
            catch (Exception ex)
            {
                report.Add($"{kind}: MISSING ({ex.Message})");
            }
        }

        BinariesStatus = string.Join(Environment.NewLine, report);
    }

    private void OpenConfigFolder()
    {
        try
        {
            Directory.CreateDirectory(_configuration.RootDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _configuration.RootDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    private static AppSettings Copy(AppSettings source) => new()
    {
        ActiveProfile = source.ActiveProfile,
        BinariesPath = source.BinariesPath,
        AutoConnectOnStart = source.AutoConnectOnStart,
        MinimizeToTray = source.MinimizeToTray,
        LogRetentionDays = source.LogRetentionDays,
        ShowDebugLogs = source.ShowDebugLogs,
        MaxLogEntries = source.MaxLogEntries,
        Appearance = source.Appearance,
    };
}
