using System.Net;
using Eslinga.Core.Engine;
using Eslinga.Tests.TestHelpers;
using Xunit;

namespace Eslinga.Tests;

public sealed class WslAndVhdxTests : IDisposable
{
    private readonly string _tempRoot;

    public WslAndVhdxTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"eslinga-wsl-tests-{Guid.NewGuid():N}");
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
    public async Task DistroExists_CleansUtf16NulCharacters()
    {
        MockProcessRunner runner = new();
        runner.When(i => i.FileName == "wsl.exe" && i.JoinedArguments == "--list --quiet",
            0,
            stdout: "U\0b\0u\0n\0t\0u\0\r\n\0b\0a\0r\0e\0-\0d\0o\0c\0k\0e\0r\0\r\n");

        WslManager wsl = new(runner);

        Assert.True(await wsl.DistroExistsAsync("bare-docker"));
        Assert.False(await wsl.DistroExistsAsync("missing-distro"));
    }

    [Fact]
    public async Task MountAndVerify_ThrowsWhenVhdxFileDoesNotExist()
    {
        MockProcessRunner runner = new();
        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);

        string missingPath = Path.Combine(_tempRoot, "missing.vhdx");

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            vhdx.MountAndVerifyAsync("bare-docker", missingPath, "dockerd-data", "/mnt/docker-data", "/mnt/docker-data/docker"));

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task MountAndVerify_ThrowsWhenAttachFailsAndLabelNotFound()
    {
        string vhdxPath = Path.Combine(_tempRoot, "data.vhdx");
        await File.WriteAllTextAsync(vhdxPath, "stub-vhdx");

        MockProcessRunner runner = new();
        runner.When(i => i.WslCommand?.Contains("blkid -L", StringComparison.Ordinal) == true, 0, stdout: "");
        runner.When(i => i.JoinedArguments.Contains("--mount", StringComparison.Ordinal), 1, stderr: "WSL mount failed");

        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            vhdx.MountAndVerifyAsync("bare-docker", vhdxPath, "dockerd-data", "/mnt/docker-data", "/mnt/docker-data/docker"));

        Assert.Contains("Could not attach", ex.Message);
    }

    [Fact]
    public async Task MountAndVerify_ThrowsWhenLabelVerificationScriptFails()
    {
        string vhdxPath = Path.Combine(_tempRoot, "data.vhdx");
        await File.WriteAllTextAsync(vhdxPath, "stub-vhdx");

        MockProcessRunner runner = new();
        runner.When(i => i.WslCommand?.Contains("blkid -L", StringComparison.Ordinal) == true, 0, stdout: "/dev/sdc");
        runner.When(i => i.DecodedWslScript?.Contains("findmnt -n -o SOURCE", StringComparison.Ordinal) == true,
            1,
            stderr: "No block device found with ext4 label dockerd-data");

        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            vhdx.MountAndVerifyAsync("bare-docker", vhdxPath, "dockerd-data", "/mnt/docker-data", "/mnt/docker-data/docker"));
    }

    [Fact]
    public async Task InitializeAndFormatNewVhdx_PreservesExistingDisk()
    {
        string vhdxPath = Path.Combine(_tempRoot, "existing.vhdx");
        await File.WriteAllTextAsync(vhdxPath, "existing-data");

        MockProcessRunner runner = new();
        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);

        await vhdx.InitializeAndFormatNewVhdxAsync("bare-docker", vhdxPath, 256, "dockerd-data");

        Assert.Empty(runner.Invocations);
        Assert.Equal("existing-data", await File.ReadAllTextAsync(vhdxPath));
    }

    [Fact]
    public async Task InitializeAndFormatNewVhdx_CreatesAttachesAndFormatsWhenMissing()
    {
        string vhdxPath = Path.Combine(_tempRoot, "new.vhdx");
        int lsblkCalls = 0;

        MockProcessRunner runner = new();
        runner.When(i => i.WslCommand == "lsblk -dn -o NAME", _ =>
        {
            lsblkCalls++;
            string output = lsblkCalls == 1 ? "sda\nsdb\n" : "sda\nsdb\nsdc\n";
            return new(0, output, string.Empty, TimeSpan.Zero, false);
        });
        runner.When(i => i.FileName == "diskpart.exe", _ =>
        {
            File.WriteAllText(vhdxPath, "created-vhdx");
            return new(0, "DiskPart successfully created the virtual disk file.", string.Empty, TimeSpan.Zero, false);
        });

        WslManager wsl = new(runner);
        VhdxManager vhdx = new(wsl, runner, TimeSpan.Zero);

        await vhdx.InitializeAndFormatNewVhdxAsync("bare-docker", vhdxPath, 128, "dockerd-data");

        Assert.True(File.Exists(vhdxPath));
        Assert.Contains(runner.Invocations, i => i.FileName == "diskpart.exe");
        Assert.Contains(runner.Invocations, i => i.FileName == "wsl.exe" && i.JoinedArguments.Contains("--mount", StringComparison.Ordinal));
        Assert.Contains(runner.Invocations, i => i.DecodedWslScript?.Contains("mkfs.ext4 -F -L 'dockerd-data' '/dev/sdc'", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task GetDistroIpv4Address_ParsesValidEth0IpAndRejectsEmptyInvalidOrLoopback()
    {
        const string sampleOutput = """
            1: lo    inet 10.255.255.254/32 brd 10.255.255.254 scope global lo\       valid_lft forever preferred_lft forever
            2: eth0    inet 172.25.94.81/20 brd 172.25.95.255 scope global eth0\       valid_lft forever preferred_lft forever
            3: br-1a556446e949    inet 172.20.0.1/16 brd 172.20.255.255 scope global br-1a556446e949\       valid_lft forever preferred_lft forever
            4: docker0    inet 172.17.0.1/16 brd 172.17.255.255 scope global docker0\       valid_lft forever preferred_lft forever
            6: br-e563b540e8d0    inet 172.18.0.1/16 brd 172.18.255.255 scope global br-e563b540e8d0\       valid_lft forever preferred_lft forever
            16: virbr0    inet 192.168.122.1/24 brd 192.168.122.255 scope global virbr0\       valid_lft forever preferred_lft forever
            """;

        MockProcessRunner runnerOk = new();
        runnerOk.When(i => i.WslCommand == "ip -4 -o addr show scope global",
            0,
            stdout: sampleOutput);

        WslManager wslOk = new(runnerOk);
        IPAddress? resolved = await wslOk.GetDistroIpv4AddressAsync("bare-docker");
        Assert.Equal(IPAddress.Parse("172.25.94.81"), resolved);

        Assert.Null(WslManager.ParseDistroIpv4Address("""
            1: lo    inet 127.0.0.1/8 scope global lo\       valid_lft forever
            4: docker0    inet 172.17.0.1/16 scope global docker0\       valid_lft forever
            6: br-e563b540e8d0    inet 172.18.0.1/16 scope global br-e563b540e8d0\       valid_lft forever
            """));

        Assert.Null(WslManager.ParseDistroIpv4Address(string.Empty));
        Assert.Null(WslManager.ParseDistroIpv4Address("not-an-ip"));
    }
}
