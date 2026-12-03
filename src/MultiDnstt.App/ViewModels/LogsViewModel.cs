using System.Collections.ObjectModel;
using System.Windows;
using Microsoft.Win32;
using MultiDnstt.Core.Logging;

namespace MultiDnstt.App.ViewModels;

/// <summary>Live log viewer with category filtering, pause, export and open-on-disk.</summary>
public sealed class LogsViewModel : ViewModelBase
{
    private const int MaxVisible = 2000;

    private readonly ILogService _log;
    private readonly System.Windows.Threading.DispatcherTimer _timer;

    private string _selectedCategory = "all";
    private string _filter = string.Empty;
    private bool _paused;
    private int _pendingSinceFlush;

    public LogsViewModel(ILogService log)
    {
        _log = log;
        Categories.Add("all");
        foreach (var category in log.Categories)
        {
            Categories.Add(category);
        }

        ClearCommand = new RelayCommand(Clear);
        ExportCommand = new RelayCommand(Export);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        PauseCommand = new RelayCommand(TogglePause);

        _log.EntryAdded += OnEntryAdded;
        _timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => FlushPending();
    }

    public ObservableCollection<string> Categories { get; } = new();

    public ObservableCollection<LogEntry> Entries { get; } = new();

    public string SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (Set(ref _selectedCategory, value ?? "all"))
            {
                Reload();
            }
        }
    }

    public string Filter
    {
        get => _filter;
        set
        {
            if (Set(ref _filter, value))
            {
                Reload();
            }
        }
    }

    public bool IsPaused
    {
        get => _paused;
        private set => Set(ref _paused, value);
    }

    public string PauseLabel => IsPaused ? "Resume" : "Pause";

    public string LogDirectory => _log.LogDirectory;

    public RelayCommand ClearCommand { get; }

    public RelayCommand ExportCommand { get; }

    public RelayCommand OpenFolderCommand { get; }

    public RelayCommand PauseCommand { get; }

    public override Task OnActivatedAsync()
    {
        _timer.Start();
        Reload();
        return Task.CompletedTask;
    }

    private void OnEntryAdded(object? sender, LogEntry entry)
    {
        if (IsPaused)
        {
            return;
        }

        if (!Matches(entry))
        {
            return;
        }

        Interlocked.Increment(ref _pendingSinceFlush);
    }

    private void FlushPending()
    {
        if (Interlocked.Exchange(ref _pendingSinceFlush, 0) == 0 || IsPaused)
        {
            return;
        }

        Reload();
    }

    private void Reload()
    {
        var snapshot = _log.Snapshot(MaxVisible).Where(Matches).ToList();
        Entries.Clear();
        foreach (var entry in snapshot)
        {
            Entries.Add(entry);
        }

        // Keep the category list fresh (clones register their own categories at runtime).
        foreach (var category in _log.Categories)
        {
            if (!Categories.Contains(category))
            {
                Categories.Add(category);
            }
        }
    }

    private bool Matches(LogEntry entry)
    {
        if (!string.Equals(SelectedCategory, "all", StringComparison.OrdinalIgnoreCase) &&
            !entry.Category.Equals(SelectedCategory, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(Filter) &&
            !entry.Message.Contains(Filter, StringComparison.OrdinalIgnoreCase) &&
            !entry.Category.Contains(Filter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private void TogglePause()
    {
        IsPaused = !IsPaused;
        OnPropertyChanged(nameof(PauseLabel));
        StatusMessage = IsPaused ? "Log stream paused." : "Log stream resumed.";
        if (!IsPaused)
        {
            Reload();
        }
    }

    private void Clear()
    {
        _log.Clear();
        Entries.Clear();
        StatusMessage = "In-memory log buffer cleared (files on disk untouched).";
    }

    private void Export()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export logs",
            Filter = "Text files (*.log;*.txt)|*.log;*.txt|All files (*.*)|*.*",
            FileName = $"multidnstt-{DateTime.Now:yyyyMMdd-HHmmss}.log",
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var category = string.Equals(SelectedCategory, "all", StringComparison.OrdinalIgnoreCase)
                ? null
                : SelectedCategory;
            _log.Export(dialog.FileName, category);
            StatusMessage = $"Exported to {dialog.FileName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenFolder()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _log.LogDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    public override void Dispose()
    {
        _timer.Stop();
        _log.EntryAdded -= OnEntryAdded;
    }
}
