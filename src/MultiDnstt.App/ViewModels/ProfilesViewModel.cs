using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using MultiDnstt.App.Views;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Tunnel;

namespace MultiDnstt.App.ViewModels;

/// <summary>Manages the saved configuration sets and selects the profile for the next connection.</summary>
public sealed class ProfilesViewModel : ViewModelBase
{
    private readonly IConfigurationService _configuration;
    private readonly ICloneManager _clones;
    private readonly ILogService _log;
    private readonly IConnectionManager _connection;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _refreshTimer;
    private readonly FileSystemWatcher? _profileWatcher;

    private ProfileSummary? _selected;
    private string _newProfileName = "New profile";
    private string _renameProfileName = string.Empty;
    private bool _disposed;

    public ProfilesViewModel(IConfigurationService configuration, ICloneManager clones, ILogService log, IConnectionManager connection)
    {
        _configuration = configuration;
        _clones = clones;
        _log = log;
        _connection = connection;

        RefreshCommand = new RelayCommand(() => Refresh());
        CreateCommand = new AsyncRelayCommand(CreateAsync);
        JoinCommand = new RelayCommand(Join, () => Profiles.Count >= 2);
        RenameCommand = new RelayCommand(Rename, () => Selected is not null && !string.IsNullOrWhiteSpace(RenameProfileName));
        SwitchCommand = new AsyncRelayCommand(SwitchAsync, () => Selected is not null);
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => Selected is not null && Profiles.Count > 1);
        DuplicateCommand = new AsyncRelayCommand(DuplicateAsync, () => Selected is not null);
        ImportCommand = new AsyncRelayCommand(ImportAsync);
        ExportCommand = new AsyncRelayCommand(ExportAsync, () => Selected is not null);

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            Refresh();
        };
        _profileWatcher = WatchProfiles();
        _refreshTimer.Start();
    }

    public ObservableCollection<ProfileSummary> Profiles { get; } = new();

    public string ActiveProfileName => _configuration.ActiveProfile?.Name ?? "—";

    public string NewProfileName
    {
        get => _newProfileName;
        set => Set(ref _newProfileName, value);
    }

    public string RenameProfileName
    {
        get => _renameProfileName;
        set
        {
            if (Set(ref _renameProfileName, value))
            {
                RenameCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public ProfileSummary? Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value))
            {
                RenameProfileName = value?.Name ?? string.Empty;
                RaiseCommands();
            }
        }
    }

    public RelayCommand RefreshCommand { get; }

    public AsyncRelayCommand CreateCommand { get; }

    public RelayCommand JoinCommand { get; }

    public RelayCommand RenameCommand { get; }

    public AsyncRelayCommand SwitchCommand { get; }

    public AsyncRelayCommand DeleteCommand { get; }

    public AsyncRelayCommand DuplicateCommand { get; }

    public AsyncRelayCommand ImportCommand { get; }

    public AsyncRelayCommand ExportCommand { get; }

    public override Task OnActivatedAsync()
    {
        Refresh();
        return Task.CompletedTask;
    }

    private void Refresh(string? selectedName = null)
    {
        try
        {
            var (profiles, activeChanged) = _configuration.RefreshProfiles();
            ShowProfiles(profiles, selectedName);
            if (activeChanged)
            {
                _clones.Configure(_configuration.ActiveProfile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"Could not refresh profiles: {ex.Message}";
        }
    }

    private void ShowProfiles(IReadOnlyList<ProfileSummary> profiles, string? selectedName)
    {
        var previousName = Selected?.Name;
        var renameInput = RenameProfileName;
        var ordered = profiles.OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (!Profiles.SequenceEqual(ordered))
        {
            Profiles.Clear();
            foreach (var summary in ordered)
            {
                Profiles.Add(summary);
            }
        }

        var preferredName = selectedName ?? previousName;
        var activeName = ActiveProfileName;
        Selected = Profiles.FirstOrDefault(p => string.Equals(p.Name, preferredName, StringComparison.OrdinalIgnoreCase))
            ?? Profiles.FirstOrDefault(p => string.Equals(p.Name, activeName, StringComparison.OrdinalIgnoreCase))
            ?? Profiles.FirstOrDefault();
        if (selectedName is null && previousName is not null && Selected?.Name == previousName)
        {
            RenameProfileName = renameInput;
        }
        OnPropertyChanged(nameof(ActiveProfileName));
        RaiseCommands();
    }

    private FileSystemWatcher? WatchProfiles()
    {
        if (!Directory.Exists(_configuration.ProfilesDirectory))
        {
            return null;
        }

        var watcher = new FileSystemWatcher(_configuration.ProfilesDirectory, "*.json")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        watcher.Created += (_, _) => QueueRefresh();
        watcher.Changed += (_, _) => QueueRefresh();
        watcher.Deleted += (_, _) => QueueRefresh();
        watcher.Renamed += (_, _) => QueueRefresh();
        watcher.Error += (_, _) => QueueRefresh();
        try
        {
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            watcher.Dispose();
            _log.Warn(LogCategories.Config, $"Could not watch the profiles folder: {ex.Message}");
            return null;
        }
    }

    private void QueueRefresh() => _dispatcher.InvokeAsync(() =>
    {
        if (!_disposed)
        {
            _refreshTimer.Stop();
            _refreshTimer.Start();
        }
    }, DispatcherPriority.Background);

    private async Task CreateAsync()
    {
        var name = NewProfileName?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            StatusMessage = "Enter a profile name first.";
            return;
        }

        if (Profiles.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = $"A profile named '{name}' already exists.";
            return;
        }

        var profile = _configuration.ActiveProfile?.DeepClone() ?? new Profile();
        profile.Name = name;
        profile.CreatedUtc = profile.ModifiedUtc = DateTime.UtcNow;
        await Task.Run(() => _configuration.CreateProfile(profile));
        _log.Info(LogCategories.Config, $"Profile '{profile.Name}' created.");
        StatusMessage = $"Profile '{profile.Name}' created (copy of the active profile).";
        Refresh();
    }

    private void Join()
    {
        var dialog = new JoinProfilesDialog(_configuration, Profiles) { Owner = Application.Current?.MainWindow };
        if (dialog.ShowDialog() == true && dialog.JoinedProfile is { } profile)
        {
            Refresh(profile.Name);
            StatusMessage = $"Created '{profile.Name}' with {profile.CloneCount} clones. Switch to it when you're ready to connect.";
            _log.Info(LogCategories.Config, $"Joined profiles into '{profile.Name}' ({profile.CloneCount} clones).");
        }
    }

    private void Rename()
    {
        if (Selected is not { } selected)
        {
            return;
        }

        // Starting individual clones looks up saved endpoint settings by the running profile name.
        if (string.Equals(_connection.ActiveProfileName, selected.Name, StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = $"Disconnect '{selected.Name}' before renaming it.";
            return;
        }

        try
        {
            var profile = _configuration.RenameProfile(selected.Name, RenameProfileName);
            if (profile.Name == selected.Name)
            {
                StatusMessage = $"The profile is already named '{profile.Name}'.";
                return;
            }

            if (string.Equals(profile.Name, ActiveProfileName, StringComparison.OrdinalIgnoreCase))
            {
                _clones.Configure(profile);
            }
            Refresh(profile.Name);
            StatusMessage = $"Renamed '{selected.Name}' to '{profile.Name}'.";
            _log.Info(LogCategories.Config, StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    private async Task DuplicateAsync()
    {
        if (Selected is not { } selected)
        {
            return;
        }

        var source = await Task.Run(() => _configuration.LoadProfile(selected.Name));
        var copy = source.DeepClone();
        copy.Name = UniqueName(selected.Name + " copy");
        copy.CreatedUtc = copy.ModifiedUtc = DateTime.UtcNow;
        await Task.Run(() => _configuration.CreateProfile(copy));
        StatusMessage = $"Profile '{copy.Name}' created.";
        Refresh();
    }

    private async Task SwitchAsync()
    {
        if (Selected is not { } selected)
        {
            return;
        }

        if (string.Equals(_configuration.ActiveProfile?.Name, selected.Name, StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "That profile is already active.";
            return;
        }

        try
        {
            await Task.Run(() => _configuration.SelectProfile(selected.Name));
            _clones.Configure(_configuration.ActiveProfile);
            StatusMessage = $"Selected profile: {selected.Name}. Used on the next connect.";
            _log.Info(LogCategories.Config, $"Switched to profile '{selected.Name}'.");
            OnPropertyChanged(nameof(ActiveProfileName));
            Refresh();
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    private async Task DeleteAsync()
    {
        if (Selected is not { } selected)
        {
            return;
        }

        if (_configuration.ListProfiles().Count <= 1)
        {
            StatusMessage = "The last profile cannot be deleted.";
            return;
        }

        var confirm = MessageBox.Show(
            $"Delete profile '{selected.Name}'?\n\nThis cannot be undone.",
            "Delete profile", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await Task.Run(() => _configuration.DeleteProfile(selected.Name));
            _clones.Configure(_configuration.ActiveProfile);
            StatusMessage = $"Profile '{selected.Name}' deleted.";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            Refresh();
        }
    }

    private async Task ImportAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import profile",
            Filter = "JSON profiles (*.json)|*.json|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var profile = await Task.Run(() => _configuration.ImportProfile(dialog.FileName));
            StatusMessage = $"Imported profile '{profile.Name}'.";
            Refresh();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Import failed", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusMessage = ex.Message;
        }
    }

    private async Task ExportAsync()
    {
        if (Selected is not { } selected)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Export profile",
            Filter = "JSON profiles (*.json)|*.json",
            FileName = selected.Name + ".json",
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await Task.Run(() => _configuration.ExportProfile(selected.Name, dialog.FileName));
            StatusMessage = $"Exported '{selected.Name}' (secrets removed).";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private string UniqueName(string baseName)
    {
        var name = baseName;
        var counter = 2;
        while (_configuration.ListProfiles().Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            name = $"{baseName} {counter++}";
        }

        return name;
    }

    private void RaiseCommands()
    {
        JoinCommand.RaiseCanExecuteChanged();
        RenameCommand.RaiseCanExecuteChanged();
        SwitchCommand.RaiseCanExecuteChanged();
        DeleteCommand.RaiseCanExecuteChanged();
        DuplicateCommand.RaiseCanExecuteChanged();
        ExportCommand.RaiseCanExecuteChanged();
    }

    public override void Dispose()
    {
        _disposed = true;
        _profileWatcher?.Dispose();
        _refreshTimer.Stop();
    }
}
