using Eslinga.Core.Ipc;
using Xunit;

namespace Eslinga.Tests;

public sealed class IpcTests
{
    [Fact]
    public async Task PrimaryAndSecondary_EnforceSingleInstanceAndExchangeMessages()
    {
        string instanceId = $"test-{Guid.NewGuid():N}";

        using SingleInstanceCoordinator primary = new(instanceId);
        Assert.True(primary.IsPrimary);

        List<IpcMessage> received = [];
        primary.StartServer((msg, _) =>
        {
            received.Add(msg);
            return Task.FromResult(new IpcResponse(Ok: true, ExitCode: 0, Message: $"Handled {msg.Command}"));
        });

        // Win32 Mutexes are thread-affine (re-entrant on the owning thread), so simulate the secondary
        // process on a dedicated OS thread rather than Task.Run (which may reuse the owning thread).
        await Task.Factory.StartNew(
            async () =>
            {
                using SingleInstanceCoordinator secondary = new(instanceId);
                Assert.False(secondary.IsPrimary);

                IpcResponse activateResponse = await secondary.SendToPrimaryAsync(
                    new IpcMessage("activate"),
                    TimeSpan.FromSeconds(5));

                Assert.True(activateResponse.Ok);
                Assert.Equal("Handled activate", activateResponse.Message);

                IpcResponse statusResponse = await secondary.SendToPrimaryAsync(
                    new IpcMessage("cli-forward", ["status", "--json"]),
                    TimeSpan.FromSeconds(5));

                Assert.True(statusResponse.Ok);
                Assert.Equal("Handled cli-forward", statusResponse.Message);
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        Assert.Equal(2, received.Count);
        Assert.Equal("activate", received[0].Command);
        Assert.NotNull(received[1].Arguments);
        Assert.Equal(["status", "--json"], received[1].Arguments!);

        await primary.StopServerAsync();
    }

    [Fact]
    public void DisposingPrimary_AllowsNewInstanceToBecomePrimary()
    {
        string instanceId = $"release-{Guid.NewGuid():N}";

        using (SingleInstanceCoordinator first = new(instanceId))
        {
            Assert.True(first.IsPrimary);
        }

        using SingleInstanceCoordinator second = new(instanceId);
        Assert.True(second.IsPrimary);
    }
}
