using System.Text;

namespace Eslinga.Core.Processes;

public sealed class ProcessRunRequest
{
    public required string FileName { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string? WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, string?>? EnvironmentVariables { get; init; }
    public string? StandardInput { get; init; }
    public TimeSpan? Timeout { get; init; }
    public Encoding? StandardOutputEncoding { get; init; }
    public Encoding? StandardErrorEncoding { get; init; }
    public Action<string>? OnStdoutLine { get; init; }
    public Action<string>? OnStderrLine { get; init; }
}

public sealed record ProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration,
    bool TimedOut)
{
    public bool Succeeded => !TimedOut && ExitCode == 0;

    public ProcessRunResult EnsureSuccess(string? commandDescription = null)
    {
        if (TimedOut)
        {
            throw new TimeoutException($"Process '{commandDescription ?? "command"}' timed out after {Duration.TotalSeconds:F1}s.");
        }

        if (ExitCode != 0)
        {
            throw new ProcessExecutionException(
                commandDescription ?? "command",
                ExitCode,
                StandardOutput,
                StandardError);
        }

        return this;
    }
}

public sealed class ProcessExecutionException : Exception
{
    public string CommandDescription { get; }
    public int ExitCode { get; }
    public string StandardOutput { get; }
    public string StandardError { get; }

    public ProcessExecutionException(string commandDescription, int exitCode, string standardOutput, string standardError)
        : base(BuildMessage(commandDescription, exitCode, standardError))
    {
        CommandDescription = commandDescription;
        ExitCode = exitCode;
        StandardOutput = standardOutput;
        StandardError = standardError;
    }

    private static string BuildMessage(string commandDescription, int exitCode, string standardError)
    {
        string trimmedErr = standardError.Trim();
        return string.IsNullOrEmpty(trimmedErr)
            ? $"Command '{commandDescription}' failed with exit code {exitCode}."
            : $"Command '{commandDescription}' failed with exit code {exitCode}: {trimmedErr}";
    }
}

public interface IProcessRunner
{
    Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default);
    void StartDetached(ProcessRunRequest request) { }
}
