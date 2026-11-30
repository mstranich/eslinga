using System.Net;
using Eslinga.Core.Networking;
using Xunit;

namespace Eslinga.Tests;

public sealed class HostNetworkMonitorTests
{
    [Fact]
    public async Task DebouncesBurstAndNotifiesOnlyWhenAddressActuallyChanges()
    {
        IPAddress? currentIp = IPAddress.Parse("192.168.1.10");
        FakeAddressChangeSource source = new();
        using HostNetworkMonitor monitor = new(
            () => currentIp,
            source,
            debounceInterval: TimeSpan.FromMilliseconds(40));

        List<HostAddressChangedEventArgs> changes = [];
        TaskCompletionSource<HostAddressChangedEventArgs> changedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.AddressChanged += args =>
        {
            changes.Add(args);
            changedTcs.TrySetResult(args);
        };

        monitor.Start();
        Assert.Equal(IPAddress.Parse("192.168.1.10"), monitor.CurrentAddress);

        // Burst without actual IP change should not emit AddressChanged.
        source.Raise();
        source.Raise();
        source.Raise();
        await Task.Delay(120);
        Assert.Empty(changes);

        // Rapid burst with IP change should emit a single debounced notification.
        currentIp = IPAddress.Parse("192.168.1.25");
        source.Raise();
        source.Raise();
        currentIp = IPAddress.Parse("10.0.0.42");
        source.Raise();

        HostAddressChangedEventArgs observed = await changedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(80);

        Assert.Single(changes);
        Assert.Equal(IPAddress.Parse("192.168.1.10"), observed.PreviousAddress);
        Assert.Equal(IPAddress.Parse("10.0.0.42"), observed.CurrentAddress);
        Assert.Equal(IPAddress.Parse("10.0.0.42"), monitor.CurrentAddress);
    }

    [Fact]
    public async Task Dispose_UnsubscribesAndStopsNotifications()
    {
        IPAddress? currentIp = IPAddress.Parse("192.168.1.10");
        FakeAddressChangeSource source = new();
        HostNetworkMonitor monitor = new(
            () => currentIp,
            source,
            debounceInterval: TimeSpan.FromMilliseconds(20));

        int eventCount = 0;
        monitor.AddressChanged += _ => Interlocked.Increment(ref eventCount);
        monitor.Start();
        monitor.Dispose();

        currentIp = IPAddress.Parse("192.168.1.99");
        source.Raise();
        await Task.Delay(80);

        Assert.Equal(0, eventCount);
        Assert.True(source.Disposed);
    }

    private sealed class FakeAddressChangeSource : INetworkAddressChangeSource
    {
        public bool Disposed { get; private set; }
        public event EventHandler? NetworkAddressChanged;

        public void Raise() => NetworkAddressChanged?.Invoke(this, EventArgs.Empty);

        public void Dispose() => Disposed = true;
    }
}
