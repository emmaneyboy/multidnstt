using System.Collections.Concurrent;
using System.Text;
using MultiDnstt.Core.Configuration;
using Serilog;
using Serilog.Core;

namespace MultiDnstt.Core.Logging;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warning = 2,
    Error = 3,
}

public sealed record LogEntry(
    long Sequence,
    DateTimeOffset Timestamp,
    string Category,
    LogLevel Level,
    string Message,
    string? Exception = null)
{
    public string Formatted => $"{Timestamp:HH:mm:ss.fff} [{Level}] {Message}";
}

/// <summary>Well known log categories. Clones get their own category for DNSTT and SSH.</summary>
public static class LogCategories
{
    public const string App = "app";
    public const string Connection = "connection";
    public const string Socks5 = "socks5";
    public const string HevSocks5Tunnel = "hev-socks5-tunnel";
    public const string Wintun = "wintun";
    public const string Network = "network";
    public const string Health = "health";
    public const string Config = "config";

    public static string Dnstt(int cloneId) => $"dnstt-clone-{cloneId}";

    public static string Ssh(int cloneId) => $"ssh-clone-{cloneId}";
}

public interface ILogService
{
    string LogDirectory { get; }

    LogLevel MinimumLevel { get; set; }

    /// <summary>Raised for every log entry so the GUI can stream them without polling.</summary>
    event EventHandler<LogEntry>? EntryAdded;

    void Log(string category, LogLevel level, string message, Exception? exception = null);

    void Debug(string category, string message, Exception? exception = null) =>
        Log(category, LogLevel.Debug, message, exception);

    void Info(string category, string message, Exception? exception = null) =>
        Log(category, LogLevel.Info, message, exception);

    void Warn(string category, string message, Exception? exception = null) =>
        Log(category, LogLevel.Warning, message, exception);

    void Error(string category, string message, Exception? exception = null) =>
        Log(category, LogLevel.Error, message, exception);

    IReadOnlyList<LogEntry> Snapshot(int maxCount = 1000);

    IReadOnlyList<string> Categories { get; }

    /// <summary>Clears the in-memory buffer (files on disk are untouched).</summary>
    void Clear();

    /// <summary>Writes the current in-memory buffer to a user chosen file.</summary>
    void Export(string destinationPath, string? categoryFilter = null);

    void Flush();
}

/// <summary>
/// Component oriented logging: one rolling file per category plus an in-memory ring buffer for the GUI.
/// Process output is never buffered silently, every line lands in a file as soon as it arrives.
/// </summary>
public sealed class LogService : ILogService, IDisposable
{
    private const int DefaultCapacity = 4000;

    private readonly ConcurrentDictionary<string, Logger> _loggers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _bufferGate = new();
    private readonly List<LogEntry> _buffer = new();
    private long _sequence;
    private int _capacity = DefaultCapacity;
    private int _retentionDays = 7;
    private bool _disposed;

    public LogService(IConfigurationService configuration)
    {
        LogDirectory = configuration.LogDirectory;
        _retentionDays = Math.Max(1, configuration.Settings.LogRetentionDays);
        _capacity = Math.Max(200, configuration.Settings.MaxLogEntries);
        configuration.SettingsChanged += (_, _) =>
        {
            _retentionDays = Math.Max(1, configuration.Settings.LogRetentionDays);
            _capacity = Math.Max(200, configuration.Settings.MaxLogEntries);
        };
    }

    public string LogDirectory { get; }

    public LogLevel MinimumLevel { get; set; } = LogLevel.Debug;

    public event EventHandler<LogEntry>? EntryAdded;

    public IReadOnlyList<string> Categories
    {
        get
        {
            lock (_bufferGate)
            {
                return _buffer.Select(e => e.Category).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c).ToList();
            }
        }
    }

    public void Log(string category, LogLevel level, string message, Exception? exception = null)
    {
        if (level < MinimumLevel || _disposed)
        {
            return;
        }

        category = string.IsNullOrWhiteSpace(category) ? LogCategories.App : category;
        var entry = new LogEntry(
            Interlocked.Increment(ref _sequence),
            DateTimeOffset.Now,
            category,
            level,
            message,
            exception is null ? null : FormatException(exception));

        lock (_bufferGate)
        {
            _buffer.Add(entry);
            if (_buffer.Count > _capacity)
            {
                _buffer.RemoveRange(0, _buffer.Count - _capacity);
            }
        }

        var logger = GetLogger(category);
        var line = exception is null ? message : message + Environment.NewLine + entry.Exception;
        switch (level)
        {
            case LogLevel.Debug:
                logger.Debug(line);
                break;
            case LogLevel.Info:
                logger.Information(line);
                break;
            case LogLevel.Warning:
                logger.Warning(line);
                break;
            case LogLevel.Error:
                logger.Error(line);
                break;
        }

        EntryAdded?.Invoke(this, entry);
    }

    public IReadOnlyList<LogEntry> Snapshot(int maxCount = 1000)
    {
        lock (_bufferGate)
        {
            if (_buffer.Count <= maxCount)
            {
                return _buffer.ToArray();
            }

            return _buffer.Skip(_buffer.Count - maxCount).ToArray();
        }
    }

    public void Clear()
    {
        lock (_bufferGate)
        {
            _buffer.Clear();
        }
    }

    public void Export(string destinationPath, string? categoryFilter = null)
    {
        IReadOnlyList<LogEntry> entries;
        lock (_bufferGate)
        {
            entries = _buffer.ToArray();
        }

        var builder = new StringBuilder();
        foreach (var entry in entries.Where(e =>
                     categoryFilter is null ||
                     e.Category.Contains(categoryFilter, StringComparison.OrdinalIgnoreCase)))
        {
            builder.Append(entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                .Append(" [").Append(entry.Category).Append("] ")
                .Append('[').Append(entry.Level).Append("] ")
                .Append(entry.Message);
            if (!string.IsNullOrEmpty(entry.Exception))
            {
                builder.AppendLine().Append(entry.Exception);
            }

            builder.AppendLine();
        }

        File.WriteAllText(destinationPath, builder.ToString());
    }

    public void Flush()
    {
        foreach (var logger in _loggers.Values)
        {
            (logger as IDisposable)?.Dispose();
        }

        _loggers.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var logger in _loggers.Values)
        {
            logger.Dispose();
        }

        _loggers.Clear();
        GC.SuppressFinalize(this);
    }

    private ILogger GetLogger(string category) =>
        _loggers.GetOrAdd(category, static (key, state) =>
        {
            var (directory, retention) = state;
            var fileName = Sanitize(key) + ".log";
            var logger = new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.File(
                    Path.Combine(directory, fileName),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: retention,
                    shared: true,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
            return logger;
        }, (LogDirectory, _retentionDays));

    private static string Sanitize(string category)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(category.Length);
        foreach (var c in category.ToLowerInvariant())
        {
            builder.Append(invalid.Contains(c) ? '-' : c);
        }

        return builder.ToString();
    }

    private static string FormatException(Exception exception) =>
        exception.ToString();
}
