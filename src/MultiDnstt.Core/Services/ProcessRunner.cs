using System.Diagnostics;
using System.Text;
using MultiDnstt.Core.Logging;

namespace MultiDnstt.Core.Services;

public sealed record CommandResult(int ExitCode, string StdOut, string StdErr, TimeSpan Duration)
{
    public bool Success => ExitCode == 0;

    public string Combined => string.IsNullOrWhiteSpace(StdErr) ? StdOut : StdOut + Environment.NewLine + StdErr;

    public override string ToString() => $"exit={ExitCode} {Duration.TotalMilliseconds:0}ms {Combined.Trim()}";
}

public interface IProcessRunner
{
    Task<CommandResult> RunAsync(
        string fileName,
        string arguments,
        TimeSpan timeout,
        string? category = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs short-lived helper processes (netsh, route, powershell). Output is always captured, the
/// runner never leaves a pipe unread and never throws because of a non-zero exit code.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    private readonly ILogService _log;
    private readonly ChildProcessLifetime _children;

    public ProcessRunner(ILogService log, ChildProcessLifetime children)
    {
        _log = log;
        _children = children;
    }

    public async Task<CommandResult> RunAsync(
        string fileName,
        string arguments,
        TimeSpan timeout,
        string? category = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _children.Start(process);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            try
            {
                await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await ChildProcessLifetime.StopAsync(process).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                var result = new CommandResult(-1, stdout.ToString(), stderr.ToString() + " (timed out)", stopwatch.Elapsed);
                if (category is not null)
                {
                    _log.Warn(category, $"{Path.GetFileName(fileName)} timed out after {timeout.TotalSeconds:0}s.");
                }

                return result;
            }

            // Ensure the redirected streams are flushed before reading them.
            process.WaitForExit();

            var commandResult = new CommandResult(process.ExitCode, stdout.ToString(), stderr.ToString(), stopwatch.Elapsed);
            if (category is not null && !commandResult.Success)
            {
                _log.Warn(category, $"{Path.GetFileName(fileName)} exited with code {commandResult.ExitCode}: {commandResult.Combined.Trim()}");
            }

            return commandResult;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CommandResult(-1, stdout.ToString(), ex.Message, stopwatch.Elapsed);
        }
    }
}
