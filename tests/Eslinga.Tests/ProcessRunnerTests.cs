using Eslinga.Core.Processes;
using Xunit;

namespace Eslinga.Tests;

public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task RunAsync_CapturesStdoutAndStderrSeparately_AndPreservesQuotedArgs()
    {
        ProcessRunner runner = new();
        List<string> streamedStdout = [];

        ProcessRunResult result = await runner.RunAsync(new ProcessRunRequest
        {
            FileName = "cmd.exe",
            Arguments = ["/d", "/c", "echo hello world & echo error-line 1>&2"],
            OnStdoutLine = line => streamedStdout.Add(line)
        });

        Assert.True(result.Succeeded);
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hello world", result.StandardOutput);
        Assert.Contains("error-line", result.StandardError);
        Assert.Single(streamedStdout);
    }

    [Fact]
    public async Task RunAsync_WhenTimedOut_KillsProcessAndSetsTimedOutFlag()
    {
        ProcessRunner runner = new();

        ProcessRunResult result = await runner.RunAsync(new ProcessRunRequest
        {
            FileName = "powershell.exe",
            Arguments = ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"],
            Timeout = TimeSpan.FromMilliseconds(250)
        });

        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        Assert.Throws<TimeoutException>(() => result.EnsureSuccess("sleep"));
    }

    [Fact]
    public async Task RunAsync_WhenCancelled_ThrowsOperationCanceledException()
    {
        ProcessRunner runner = new();
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync(new ProcessRunRequest
            {
                FileName = "powershell.exe",
                Arguments = ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"]
            }, cts.Token));
    }

    [Fact]
    public async Task RunAsync_EnsureSuccessThrowsProcessExecutionException_OnNonZeroExit()
    {
        ProcessRunner runner = new();

        ProcessRunResult result = await runner.RunAsync(new ProcessRunRequest
        {
            FileName = "cmd.exe",
            Arguments = ["/d", "/c", "echo failure-details 1>&2 & exit /b 42"]
        });

        Assert.Equal(42, result.ExitCode);
        ProcessExecutionException ex = Assert.Throws<ProcessExecutionException>(() => result.EnsureSuccess("cmd-fail"));
        Assert.Equal(42, ex.ExitCode);
        Assert.Contains("failure-details", ex.Message);
    }
}
