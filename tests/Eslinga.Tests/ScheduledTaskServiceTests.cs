using System.Text;
using System.Xml.Linq;
using Eslinga.Core.Configuration;
using Eslinga.Core.Engine;
using Eslinga.Tests.TestHelpers;
using Xunit;

namespace Eslinga.Tests;

public sealed class ScheduledTaskServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public ScheduledTaskServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"eslinga-task-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnableAsync_CreatesElevatedLogonTaskPointingToCurrentExeWithoutTouchingEngine()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);
        string? capturedXml = null;

        MockProcessRunner runner = new();
        runner.When(i => i.FileName == "schtasks.exe" && i.Arguments.Contains("/Query"), 1, stderr: "ERROR: The system cannot find the file specified.");
        runner.When(i => i.FileName == "schtasks.exe" && i.Arguments.Contains("/Create"), i =>
        {
            int xmlIdx = i.Arguments.ToList().IndexOf("/XML");
            string xmlPath = i.Arguments[xmlIdx + 1];
            capturedXml = File.ReadAllText(xmlPath, Encoding.Unicode);
            return new(0, "SUCCESS", string.Empty, TimeSpan.Zero, false);
        });
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");
        runner.When(i => i.WslCommand?.Contains("rc-service docker status", StringComparison.Ordinal) == true, 0, stdout: "");

        WslManager wsl = new(runner);
        ScheduledTaskService service = new(runner, wsl, new FakeElevationService());
        string exePath = Path.Combine(_tempRoot, "eslinga.exe");

        ScheduledTaskActionResult result = await service.EnableAsync(config, executablePath: exePath);

        Assert.True(result.Succeeded);
        Assert.Equal(ScheduledTaskState.NotRegistered, result.PreviousState);
        Assert.Equal(ScheduledTaskState.Enabled, result.CurrentState);
        Assert.False(result.EngineRunning);
        Assert.NotNull(capturedXml);

        XDocument doc = XDocument.Parse(capturedXml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("HighestAvailable", doc.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal("InteractiveToken", doc.Descendants(ns + "LogonType").Single().Value);
        Assert.Equal("PT30S", doc.Descendants(ns + "LogonTrigger").Single().Element(ns + "Delay")!.Value);
        Assert.Equal(Path.GetFullPath(exePath), doc.Descendants(ns + "Exec").Single().Element(ns + "Command")!.Value);

        // Must never start or stop Docker Engine.
        Assert.DoesNotContain(runner.Invocations, i => i.DecodedWslScript?.Contains("rc-service docker start", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(runner.Invocations, i => i.DecodedWslScript?.Contains("rc-service docker stop", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task DisableAsync_DisablesTaskWithoutStoppingRunningEngine()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);

        MockProcessRunner runner = new();
        runner.When(i => i.FileName == "schtasks.exe" && i.Arguments.Contains("/Query"),
            0,
            stdout: "<Task xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Settings><Enabled>true</Enabled></Settings></Task>");
        runner.When(i => i.FileName == "schtasks.exe" && i.Arguments.Contains("/Change"), 0, stdout: "SUCCESS");
        runner.When(i => i.JoinedArguments == "--list --quiet", 0, stdout: "bare-docker\n");
        runner.When(i => i.WslCommand?.Contains("rc-service docker status", StringComparison.Ordinal) == true, 0, stdout: "running");

        WslManager wsl = new(runner);
        ScheduledTaskService service = new(runner, wsl, new FakeElevationService());

        ScheduledTaskActionResult result = await service.DisableAsync(config);

        Assert.True(result.Succeeded);
        Assert.Equal(ScheduledTaskState.Enabled, result.PreviousState);
        Assert.Equal(ScheduledTaskState.Disabled, result.CurrentState);
        Assert.True(result.EngineRunning);
        Assert.Contains(runner.Invocations, i => i.FileName == "schtasks.exe" && i.Arguments.Contains("/DISABLE"));
        Assert.DoesNotContain(runner.Invocations, i => i.DecodedWslScript?.Contains("rc-service docker stop", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task DisableAsync_HandlesNotRegisteredTaskGracefully()
    {
        ConfigLoadResult config = TestConfigHelper.CreateConfigResult(_tempRoot);

        MockProcessRunner runner = new();
        runner.When(i => i.FileName == "schtasks.exe" && i.Arguments.Contains("/Query"), 1, stderr: "Not found");

        WslManager wsl = new(runner);
        ScheduledTaskService service = new(runner, wsl, new FakeElevationService());

        ScheduledTaskActionResult result = await service.DisableAsync(config);

        Assert.True(result.Succeeded);
        Assert.Equal(ScheduledTaskState.NotRegistered, result.PreviousState);
        Assert.Equal(ScheduledTaskState.NotRegistered, result.CurrentState);
        Assert.DoesNotContain(runner.Invocations, i => i.FileName == "schtasks.exe" && i.Arguments.Contains("/DISABLE"));
    }
}
