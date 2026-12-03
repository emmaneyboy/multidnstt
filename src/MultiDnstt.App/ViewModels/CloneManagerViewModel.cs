using System.Collections.ObjectModel;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Models;
using MultiDnstt.Core.Tunnel;

namespace MultiDnstt.App.ViewModels;

/// <summary>Clone Manager: add, remove, start, stop and inspect individual clones.</summary>
public sealed class CloneManagerViewModel : ViewModelBase
{
    private readonly ICloneManager _clones;
    private readonly IConfigurationService _configuration;
    private readonly IConnectionManager _connection;
    private readonly CancellationTokenSource _lifetime = new();

    private int _desiredCount = CloneLimits.Default;
    private CloneInfo? _selected;

    public CloneManagerViewModel(ICloneManager clones, IConfigurationService configuration, IConnectionManager connection)
    {
        _clones = clones;
        _configuration = configuration;
        _connection = connection;
        _desiredCount = clones.CloneCount;

        IncreaseCommand = new AsyncRelayCommand(() => SetCountAsync(_desiredCount + 1), () => !IsBusy);
        DecreaseCommand = new AsyncRelayCommand(() => SetCountAsync(_desiredCount - 1), () => !IsBusy);
        ApplyCountCommand = new AsyncRelayCommand(ApplyCountAsync, CanEdit);
        StartCloneCommand = new AsyncRelayCommand(StartSelectedAsync, CanChangeSelectedClone);
        StopCloneCommand = new AsyncRelayCommand(StopSelectedAsync, CanChangeSelectedClone);
        RestartCloneCommand = new AsyncRelayCommand(RestartSelectedAsync, CanChangeSelectedClone);
        StartAllCommand = new AsyncRelayCommand(StartAllAsync, CanEdit);
        StopAllCommand = new AsyncRelayCommand(StopAllAsync, () => _connection.ActiveProfileName is not null);

        _clones.ClonesChanged += OnClonesChanged;
        _connection.StatusChanged += OnConnectionChanged;
    }

    public ObservableCollection<CloneInfo> Clones { get; } = new();

    public Array StateValues => Enum.GetValues(typeof(ConnectionState));

    public CloneInfo? Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public int DesiredCount
    {
        get => _desiredCount;
        set
        {
            if (Set(ref _desiredCount, Math.Clamp(value, CloneLimits.Minimum, CloneLimits.Maximum)))
            {
                RaiseCommandStates();
            }
        }
    }

    public int MinimumCount => CloneLimits.Minimum;

    public int MaximumCount => CloneLimits.Maximum;

    public string CountHint => $"Clones: {DesiredCount} (min {CloneLimits.Minimum}, max {CloneLimits.Maximum}, default {CloneLimits.Default})";

    public AsyncRelayCommand IncreaseCommand { get; }

    public AsyncRelayCommand DecreaseCommand { get; }

    public AsyncRelayCommand ApplyCountCommand { get; }

    public AsyncRelayCommand StartCloneCommand { get; }

    public AsyncRelayCommand StopCloneCommand { get; }

    public AsyncRelayCommand RestartCloneCommand { get; }

    public AsyncRelayCommand StartAllCommand { get; }

    public AsyncRelayCommand StopAllCommand { get; }

    public override Task OnActivatedAsync()
    {
        DesiredCount = _clones.CloneCount;
        SyncCollection();
        return Task.CompletedTask;
    }

    private async Task SetCountAsync(int count)
    {
        DesiredCount = Math.Clamp(count, CloneLimits.Minimum, CloneLimits.Maximum);
        await Task.CompletedTask;
    }

    private Task ApplyCountAsync() => RunAsync(async () =>
    {
        var profile = _configuration.ActiveProfile ?? throw new InvalidOperationException("No active profile.");
        if (_connection.ActiveProfileName is { } runningName && !string.Equals(runningName, profile.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Disconnect before changing the clone count for a different profile.");
        }

        var count = DesiredCount;
        if (_connection.ActiveProfileName is not null)
        {
            await _clones.SetCloneCountAsync(count, _lifetime.Token);
        }

        profile.CloneCount = count;
        _configuration.UpdateProfile(profile);
        _clones.Configure(profile);
        StatusMessage = $"Clone count set to {count}.";
    });

    private Task StartSelectedAsync() => RunAsync(async () =>
    {
        if (Selected is not { Id: var id })
        {
            return;
        }

        await _clones.StartCloneAsync(id, _lifetime.Token, _connection.ActiveProfileName);
        StatusMessage = $"Started clone #{id} with its saved settings.";
    });

    private Task StopSelectedAsync() => RunAsync(async () =>
    {
        if (Selected is not { Id: var id })
        {
            return;
        }

        await _clones.StopCloneAsync(id, _lifetime.Token);
        StatusMessage = $"Clone #{id} stopped.";
    });

    private Task RestartSelectedAsync() => RunAsync(async () =>
    {
        if (Selected is not { Id: var id })
        {
            return;
        }

        await _clones.RestartCloneAsync(id, _lifetime.Token);
        StatusMessage = $"Restarting clone #{id} with its saved settings.";
    });

    private Task StartAllAsync() => RunAsync(async () =>
    {
        if (_connection.ActiveProfileName is not null)
        {
            await _clones.StartAllAsync(_lifetime.Token);
            StatusMessage = "Starting available clones.";
        }
        else
        {
            StatusMessage = await _connection.ConnectAsync(_lifetime.Token) ?? "Clone workers started.";
        }
    });

    private Task StopAllAsync() => RunAsync(async () =>
    {
        await Task.Run(() => _connection.DisconnectAsync(_lifetime.Token));
        StatusMessage = "Disconnected.";
    });

    private bool CanEdit() => !IsBusy && _connection.State is not
        (ConnectionState.Starting or ConnectionState.Stopping);

    private bool CanChangeSelectedClone() => Selected is not null && _connection.ActiveProfileName is not null && CanEdit();

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        RaiseCommandStates();
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Cancelled.";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
            SyncCollection();
            RaiseCommandStates();
        }
    }

    private void OnClonesChanged(object? sender, EventArgs e) =>
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(SyncCollection);

    private void OnConnectionChanged(object? sender, EventArgs e) =>
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(RaiseCommandStates);

    private void SyncCollection()
    {
        var snapshot = _clones.Snapshot;
        for (var i = 0; i < snapshot.Count; i++)
        {
            if (i < Clones.Count)
            {
                if (!ReferenceEquals(Clones[i], snapshot[i]))
                {
                    Clones[i] = snapshot[i];
                }
            }
            else
            {
                Clones.Add(snapshot[i]);
            }
        }

        while (Clones.Count > snapshot.Count)
        {
            Clones.RemoveAt(Clones.Count - 1);
        }

        if ((Selected is null || !Clones.Contains(Selected)) && Clones.Count > 0)
        {
            Selected = Clones[0];
        }
    }

    private void RaiseCommandStates()
    {
        IncreaseCommand.RaiseCanExecuteChanged();
        DecreaseCommand.RaiseCanExecuteChanged();
        ApplyCountCommand.RaiseCanExecuteChanged();
        StartCloneCommand.RaiseCanExecuteChanged();
        StopCloneCommand.RaiseCanExecuteChanged();
        RestartCloneCommand.RaiseCanExecuteChanged();
        StartAllCommand.RaiseCanExecuteChanged();
        StopAllCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CountHint));
    }

    public override void Dispose()
    {
        _clones.ClonesChanged -= OnClonesChanged;
        _connection.StatusChanged -= OnConnectionChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
