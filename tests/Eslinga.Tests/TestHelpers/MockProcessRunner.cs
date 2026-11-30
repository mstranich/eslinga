using System.Text;
using System.Text.RegularExpressions;
using Eslinga.Core.Configuration;
using Eslinga.Core.Engine;
using Eslinga.Core.Processes;
using Eslinga.Core.Security;

namespace Eslinga.Tests.TestHelpers;

internal sealed record RecordedInvocation(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? DecodedWslScript,
    string? WslCommand)
{
    public string JoinedArguments => string.Join(' ', Arguments);
}

internal sealed partial class MockProcessRunner : IProcessRunner
{
    private readonly List<(Func<RecordedInvocation, bool> Predicate, Func<RecordedInvocation, ProcessRunResult> Handler)> _rules = [];
    private readonly List<RecordedInvocation> _invocations = [];
    private readonly Func<RecordedInvocation, ProcessRunResult> _fallback;

    public IReadOnlyList<RecordedInvocation> Invocations => _invocations;

    public MockProcessRunner(Func<RecordedInvocation, ProcessRunResult>? fallback = null)
    {
        _fallback = fallback ?? (_ => new ProcessRunResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(1), false));
    }

    [GeneratedRegex(@"printf\s+'%s'\s+'(?<b64>[A-Za-z0-9+/=]+)'\s*\|\s*base64\s+-d\s*\|\s*sh")]
    private static partial Regex Base64ScriptRegex();

    public MockProcessRunner When(Func<RecordedInvocation, bool> predicate, Func<RecordedInvocation, ProcessRunResult> handler)
    {
        _rules.Add((predicate, handler));
        return this;
    }

    public MockProcessRunner When(Func<RecordedInvocation, bool> predicate, int exitCode, string stdout = "", string stderr = "")
    {
        return When(predicate, _ => new ProcessRunResult(exitCode, stdout, stderr, TimeSpan.FromMilliseconds(1), false));
    }

    public void StartDetached(ProcessRunRequest request)
        => _invocations.Add(CreateInvocation(request));

    public Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        RecordedInvocation invocation = CreateInvocation(request);
        _invocations.Add(invocation);

        for (int i = _rules.Count - 1; i >= 0; i--)
        {
            if (_rules[i].Predicate(invocation))
            {
                return Task.FromResult(_rules[i].Handler(invocation));
            }
        }

        return Task.FromResult(_fallback(invocation));
    }

    private static RecordedInvocation CreateInvocation(ProcessRunRequest request)
    {
        string? wslCommand = null;
        string? decodedScript = null;

        if (string.Equals(request.FileName, "wsl.exe", StringComparison.OrdinalIgnoreCase))
        {
            int shIndex = -1;
            for (int i = 0; i < request.Arguments.Count - 2; i++)
            {
                if (request.Arguments[i] is "sh" && request.Arguments[i + 1] is "-lc" or "-c")
                {
                    shIndex = i + 2;
                    break;
                }
            }

            if (shIndex >= 0)
            {
                wslCommand = request.Arguments[shIndex];
                Match match = Base64ScriptRegex().Match(wslCommand);
                if (match.Success)
                {
                    decodedScript = Encoding.UTF8.GetString(Convert.FromBase64String(match.Groups["b64"].Value));
                }
            }
        }

        return new RecordedInvocation(request.FileName, request.Arguments.ToArray(), decodedScript, wslCommand);
    }
}

internal sealed class InMemoryEnvironmentVariableService : IEnvironmentVariableService
{
    public Dictionary<string, string?> ProcessVars { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string?> UserVars { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string?> MachineVars { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? GetVariable(string name, EnvironmentVariableTarget target)
    {
        Dictionary<string, string?> store = GetStore(target);
        return store.TryGetValue(name, out string? value) ? value : null;
    }

    public void SetVariable(string name, string? value, EnvironmentVariableTarget target)
    {
        Dictionary<string, string?> store = GetStore(target);
        if (value is null)
        {
            store.Remove(name);
        }
        else
        {
            store[name] = value;
        }
    }

    public string GetDockerHostValue(EslingaConfig config)
        => $"tcp://127.0.0.1:{config.WindowsCli.TlsPort}";

    public void SetDockerClientEnvironment(EslingaConfig config, ResolvedConfigPaths paths, bool persist)
    {
        string host = GetDockerHostValue(config);
        string certPath = Path.GetFullPath(paths.ClientCertificates);

        SetVariable("DOCKER_HOST", host, EnvironmentVariableTarget.Process);
        SetVariable("DOCKER_TLS_VERIFY", "1", EnvironmentVariableTarget.Process);
        SetVariable("DOCKER_CERT_PATH", certPath, EnvironmentVariableTarget.Process);

        if (persist)
        {
            SetVariable("DOCKER_HOST", host, EnvironmentVariableTarget.User);
            SetVariable("DOCKER_TLS_VERIFY", "1", EnvironmentVariableTarget.User);
            SetVariable("DOCKER_CERT_PATH", certPath, EnvironmentVariableTarget.User);
        }
    }

    public void SetComposeWindowsPathConversion()
    {
        SetVariable("COMPOSE_CONVERT_WINDOWS_PATHS", "1", EnvironmentVariableTarget.Process);
        SetVariable("COMPOSE_CONVERT_WINDOWS_PATHS", "1", EnvironmentVariableTarget.User);
    }

    public void ClearManagedEnvironment(EslingaConfig config)
    {
        string expectedHost = GetDockerHostValue(config);
        if (string.Equals(GetVariable("DOCKER_HOST", EnvironmentVariableTarget.User), expectedHost, StringComparison.OrdinalIgnoreCase))
        {
            SetVariable("DOCKER_HOST", null, EnvironmentVariableTarget.User);
            SetVariable("DOCKER_TLS_VERIFY", null, EnvironmentVariableTarget.User);
            SetVariable("DOCKER_CERT_PATH", null, EnvironmentVariableTarget.User);
        }

        if (string.Equals(GetVariable("COMPOSE_CONVERT_WINDOWS_PATHS", EnvironmentVariableTarget.User), "1", StringComparison.Ordinal))
        {
            SetVariable("COMPOSE_CONVERT_WINDOWS_PATHS", null, EnvironmentVariableTarget.User);
        }
    }

    public void AddDirectoryToUserPath(string directory)
    {
        string? existing = GetVariable("Path", EnvironmentVariableTarget.User);
        SetVariable("Path", string.IsNullOrEmpty(existing) ? directory : $"{existing};{directory}", EnvironmentVariableTarget.User);
    }

    public void RefreshProcessPath()
    {
        string machine = GetVariable("Path", EnvironmentVariableTarget.Machine) ?? string.Empty;
        string user = GetVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty;
        SetVariable("Path", $"{machine};{user}".Trim(';'), EnvironmentVariableTarget.Process);
    }

    private Dictionary<string, string?> GetStore(EnvironmentVariableTarget target) => target switch
    {
        EnvironmentVariableTarget.Process => ProcessVars,
        EnvironmentVariableTarget.User => UserVars,
        EnvironmentVariableTarget.Machine => MachineVars,
        _ => throw new ArgumentOutOfRangeException(nameof(target))
    };
}

internal sealed class FakeElevationService : IElevationService
{
    public bool IsElevated() => true;

    public UserIdentityInfo GetCurrentUser()
        => new(@"TESTPC\tester", "S-1-5-21-1000-1000-1000-1001", IsElevated: true, IsLocalSystem: false);

    public DesktopSessionCheckResult CheckDesktopSessionUserMatch()
        => new(false, @"TESTPC\tester", @"TESTPC\tester", null);
}

internal static class TestConfigHelper
{
    public static ConfigLoadResult CreateConfigResult(string tempRoot, string distributionName = "bare-docker", bool writeConfigFile = true)
    {
        string etcDir = Path.Combine(tempRoot, "etc");
        Directory.CreateDirectory(etcDir);
        string configPath = Path.Combine(etcDir, "config.json");
        EslingaConfig config = new()
        {
            DistributionName = distributionName,
            Alpine = new AlpineConfig
            {
                Branch = "v3.24",
                Version = "3.24.1"
            }
        };

        if (writeConfigFile)
        {
            new ConfigStore().SaveAtomic(configPath, config);
        }

        ResolvedConfigPaths paths = PathResolver.ResolveAll(config, etcDir);
        return new ConfigLoadResult(config, paths, configPath, etcDir, LoadedFromUserFile: writeConfigFile);
    }
}
