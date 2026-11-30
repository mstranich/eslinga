using System.Text;
using Eslinga.Core.Processes;

namespace Eslinga.Core.Engine;

public interface IWslManager
{
    Task<bool> IsWslOperationalAsync(CancellationToken cancellationToken = default);
    Task UpdateWslAsync(CancellationToken cancellationToken = default);
    Task SetDefaultVersion2Async(CancellationToken cancellationToken = default);
    Task<bool> DistroExistsAsync(string distributionName, CancellationToken cancellationToken = default);
    Task ImportDistroAsync(string distributionName, string installDirectory, string rootfsTarPath, CancellationToken cancellationToken = default);
    Task ExportDistroAsync(string distributionName, string outputTarPath, CancellationToken cancellationToken = default);
    Task TerminateDistroAsync(string distributionName, CancellationToken cancellationToken = default);
    Task UnregisterDistroAsync(string distributionName, CancellationToken cancellationToken = default);
    Task<ProcessRunResult> MountVhdxBareAsync(string vhdxPath, CancellationToken cancellationToken = default);
    Task<ProcessRunResult> UnmountVhdxAsync(string vhdxPath, CancellationToken cancellationToken = default);
    Task<ProcessRunResult> RunScriptAsync(string distributionName, string script, string user = "root", bool throwOnError = true, CancellationToken cancellationToken = default);
    Task<string> RunCommandOutputAsync(string distributionName, string command, string user = "root", bool allowFailure = false, CancellationToken cancellationToken = default);
    Task<bool> IsDockerEngineRunningAsync(string distributionName, CancellationToken cancellationToken = default);
    Task EnsureDistroKeepAliveAsync(string distributionName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task StopDistroKeepAliveAsync(string distributionName, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>
/// Wraps <c>wsl.exe</c> operations using <see cref="IProcessRunner"/> with UTF-8 normalization.
/// </summary>
public sealed class WslManager : IWslManager
{
    private static readonly IReadOnlyDictionary<string, string?> WslEnvironment = new Dictionary<string, string?>
    {
        ["WSL_UTF8"] = "1"
    };

    private readonly IProcessRunner _processRunner;

    public WslManager(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public async Task<bool> IsWslOperationalAsync(CancellationToken cancellationToken = default)
    {
        ProcessRunResult versionResult = await RunWslAsync(["--version"], cancellationToken).ConfigureAwait(false);
        if (!versionResult.Succeeded)
        {
            return false;
        }

        ProcessRunResult statusResult = await RunWslAsync(["--status"], cancellationToken).ConfigureAwait(false);
        return statusResult.Succeeded;
    }

    public async Task UpdateWslAsync(CancellationToken cancellationToken = default)
    {
        ProcessRunResult result = await RunWslAsync(["--update"], cancellationToken).ConfigureAwait(false);
        result.EnsureSuccess("wsl --update");
    }

    public async Task SetDefaultVersion2Async(CancellationToken cancellationToken = default)
    {
        ProcessRunResult result = await RunWslAsync(["--set-default-version", "2"], cancellationToken).ConfigureAwait(false);
        result.EnsureSuccess("wsl --set-default-version 2");
    }

    public async Task<bool> DistroExistsAsync(string distributionName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);

        ProcessRunResult result = await RunWslAsync(["--list", "--quiet"], cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return false;
        }

        string cleaned = CleanOutput(result.StandardOutput);
        string[] lines = cleaned.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string line in lines)
        {
            if (string.Equals(line.Trim(), distributionName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task ImportDistroAsync(string distributionName, string installDirectory, string rootfsTarPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootfsTarPath);

        Directory.CreateDirectory(installDirectory);
        ProcessRunResult result = await RunWslAsync(
            ["--import", distributionName, installDirectory, rootfsTarPath, "--version", "2"],
            cancellationToken).ConfigureAwait(false);
        result.EnsureSuccess($"wsl --import {distributionName}");
    }

    public async Task ExportDistroAsync(string distributionName, string outputTarPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputTarPath);

        ProcessRunResult result = await RunWslAsync(
            ["--export", distributionName, outputTarPath],
            cancellationToken).ConfigureAwait(false);
        result.EnsureSuccess($"wsl --export {distributionName}");
    }

    public async Task TerminateDistroAsync(string distributionName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);

        ProcessRunResult result = await RunWslAsync(["--terminate", distributionName], cancellationToken).ConfigureAwait(false);
        result.EnsureSuccess($"wsl --terminate {distributionName}");
    }

    public async Task UnregisterDistroAsync(string distributionName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);

        ProcessRunResult result = await RunWslAsync(["--unregister", distributionName], cancellationToken).ConfigureAwait(false);
        result.EnsureSuccess($"wsl --unregister {distributionName}");
    }

    public Task<ProcessRunResult> MountVhdxBareAsync(string vhdxPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vhdxPath);
        return RunWslAsync(["--mount", vhdxPath, "--vhd", "--bare"], cancellationToken);
    }

    public Task<ProcessRunResult> UnmountVhdxAsync(string vhdxPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vhdxPath);
        return RunWslAsync(["--unmount", vhdxPath], cancellationToken);
    }

    public async Task<ProcessRunResult> RunScriptAsync(
        string distributionName,
        string script,
        string user = "root",
        bool throwOnError = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);
        ArgumentNullException.ThrowIfNull(script);

        string normalized = script.Replace("\r\n", "\n", StringComparison.Ordinal);
        string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(normalized));
        string shCommand = $"printf '%s' '{base64}' | base64 -d | sh";

        ProcessRunResult result = await RunWslAsync(
            ["-d", distributionName, "-u", user, "--", "sh", "-lc", shCommand],
            cancellationToken).ConfigureAwait(false);

        if (throwOnError)
        {
            result.EnsureSuccess($"wsl script in {distributionName}");
        }

        return result;
    }

    public async Task<string> RunCommandOutputAsync(
        string distributionName,
        string command,
        string user = "root",
        bool allowFailure = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        ProcessRunResult result = await RunWslAsync(
            ["-d", distributionName, "-u", user, "--", "sh", "-lc", command],
            cancellationToken).ConfigureAwait(false);

        if (!allowFailure)
        {
            result.EnsureSuccess($"wsl command '{command}' in {distributionName}");
        }

        return CleanOutput(result.StandardOutput).Trim();
    }

    public async Task<bool> IsDockerEngineRunningAsync(string distributionName, CancellationToken cancellationToken = default)
    {
        if (!await DistroExistsAsync(distributionName, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        string state = await RunCommandOutputAsync(
            distributionName,
            "rc-service docker status >/dev/null 2>&1 && echo running || true",
            allowFailure: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return string.Equals(state, "running", StringComparison.Ordinal);
    }

    public async Task EnsureDistroKeepAliveAsync(string distributionName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);

        string alive = await RunCommandOutputAsync(
            distributionName,
            "if [ -f /run/bare-docker/keepalive.pid ] && kill -0 \"$(cat /run/bare-docker/keepalive.pid)\" 2>/dev/null; then echo alive; fi",
            allowFailure: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (string.Equals(alive, "alive", StringComparison.Ordinal))
        {
            return;
        }

        _processRunner.StartDetached(new ProcessRunRequest
        {
            FileName = "wsl.exe",
            Arguments =
            [
                "-d", distributionName, "-u", "root", "--", "sh", "-c",
                "mkdir -p /run/bare-docker && echo $$ > /run/bare-docker/keepalive.pid && exec tail -f /dev/null"
            ],
            EnvironmentVariables = WslEnvironment
        });
    }

    public async Task StopDistroKeepAliveAsync(string distributionName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);

        await RunScriptAsync(
            distributionName,
            "if [ -f /run/bare-docker/keepalive.pid ]; then kill \"$(cat /run/bare-docker/keepalive.pid)\" 2>/dev/null || true; rm -f /run/bare-docker/keepalive.pid; fi",
            throwOnError: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static string CleanOutput(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Replace("\0", string.Empty, StringComparison.Ordinal)
            .Replace("\uFEFF", string.Empty, StringComparison.Ordinal);
    }

    public static string QuoteShellArg(string value)
        => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private Task<ProcessRunResult> RunWslAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        return _processRunner.RunAsync(new ProcessRunRequest
        {
            FileName = "wsl.exe",
            Arguments = arguments,
            EnvironmentVariables = WslEnvironment,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        }, cancellationToken);
    }
}
