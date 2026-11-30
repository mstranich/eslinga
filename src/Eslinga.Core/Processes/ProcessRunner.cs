using System.Diagnostics;
using System.Text;

namespace Eslinga.Core.Processes;

/// <summary>
/// Asynchronous external process runner with timeout, cancellation tree-kill, and separate stdout/stderr capture.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    public void StartDetached(ProcessRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FileName);

        ProcessStartInfo startInfo = BuildStartInfo(request, redirectStdio: false);
        using Process process = new() { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start detached process '{request.FileName}'.");
        }
    }

    public async Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FileName);

        cancellationToken.ThrowIfCancellationRequested();

        ProcessStartInfo startInfo = BuildStartInfo(request, redirectStdio: true);

        Stopwatch stopwatch = Stopwatch.StartNew();
        using Process process = new() { StartInfo = startInfo };

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process '{request.FileName}'.");
        }

        if (request.StandardInput is not null)
        {
            await process.StandardInput.WriteAsync(request.StandardInput.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();
        }

        Task<string> stdoutTask = ReadStreamLinesAsync(process.StandardOutput, request.OnStdoutLine);
        Task<string> stderrTask = ReadStreamLinesAsync(process.StandardError, request.OnStderrLine);

        using CancellationTokenSource? timeoutCts = request.Timeout is { } timeout && timeout > TimeSpan.Zero
            ? new CancellationTokenSource(timeout)
            : null;
        using CancellationTokenSource linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            await ObserveStreamReadersAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts is not null && timeoutCts.IsCancellationRequested)
        {
            timedOut = true;
            TryKillProcessTree(process);
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        stopwatch.Stop();

        int exitCode = timedOut ? -1 : process.ExitCode;
        return new ProcessRunResult(exitCode, stdout, stderr, stopwatch.Elapsed, timedOut);
    }

    private static ProcessStartInfo BuildStartInfo(ProcessRunRequest request, bool redirectStdio)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = request.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirectStdio,
            RedirectStandardError = redirectStdio,
            RedirectStandardInput = redirectStdio && request.StandardInput is not null
        };

        if (redirectStdio)
        {
            startInfo.StandardOutputEncoding = request.StandardOutputEncoding ?? Encoding.UTF8;
            startInfo.StandardErrorEncoding = request.StandardErrorEncoding ?? Encoding.UTF8;
        }

        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            startInfo.WorkingDirectory = request.WorkingDirectory;
        }

        foreach (string arg in request.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (request.EnvironmentVariables is not null)
        {
            foreach (KeyValuePair<string, string?> kv in request.EnvironmentVariables)
            {
                if (kv.Value is null)
                {
                    startInfo.Environment.Remove(kv.Key);
                }
                else
                {
                    startInfo.Environment[kv.Key] = kv.Value;
                }
            }
        }

        return startInfo;
    }

    private static async Task<string> ReadStreamLinesAsync(StreamReader reader, Action<string>? onLine)
    {
        StringBuilder builder = new();
        while (true)
        {
            string? line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (builder.Length > 0)
            {
                builder.AppendLine();
            }

            builder.Append(line);
            onLine?.Invoke(line);
        }

        return builder.ToString();
    }

    private static async Task ObserveStreamReadersAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch
        {
            // Ignore stream read errors while tearing down a cancelled process.
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process may have exited concurrently.
        }
    }
}
