using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using Xunit;

namespace MultiDnstt.Tests;

/// <summary>Captures log entries in memory so tests can assert on component behaviour.</summary>
public sealed class FakeLogService : ILogService
{
    private readonly List<(string Category, LogLevel Level, string Message)> _entries = new();
    private readonly object _gate = new();

    public string LogDirectory { get; } = Path.GetTempPath();

    public LogLevel MinimumLevel { get; set; } = LogLevel.Debug;

    public event EventHandler<LogEntry>? EntryAdded;

    public IReadOnlyList<(string Category, LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToList();
            }
        }
    }

    public void Log(string category, LogLevel level, string message, Exception? exception = null)
    {
        lock (_gate)
        {
            _entries.Add((category, level, message));
        }

        EntryAdded?.Invoke(this, new LogEntry(0, DateTimeOffset.Now, category, level, message, exception?.ToString()));
    }

    public IReadOnlyList<LogEntry> Snapshot(int maxCount = 1000) =>
        Entries.Select(e => new LogEntry(0, DateTimeOffset.Now, e.Category, e.Level, e.Message)).ToList();

    public IReadOnlyList<string> Categories => Entries.Select(e => e.Category).Distinct().ToList();

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public void Export(string destinationPath, string? categoryFilter = null)
    {
    }

    public void Flush()
    {
    }
}
