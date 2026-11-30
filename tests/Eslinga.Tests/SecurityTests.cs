using Eslinga.Core.Security;
using Xunit;

namespace Eslinga.Tests;

public sealed class SecurityTests
{
    [Fact]
    public void ElevationService_DetectsDesktopSessionMismatch()
    {
        ElevationService matchingService = new(() =>
        {
            ElevationService real = new();
            UserIdentityInfo current = real.GetCurrentUser();
            return current;
        });

        DesktopSessionCheckResult matchResult = matchingService.CheckDesktopSessionUserMatch();
        Assert.False(matchResult.IsMismatch);

        ElevationService mismatchService = new(() => new UserIdentityInfo(
            AccountName: @"WORKSTATION\desktop-user",
            Sid: "S-1-5-21-0000000000-0000000000-0000000000-9999",
            IsElevated: false,
            IsLocalSystem: false));

        DesktopSessionCheckResult mismatchResult = mismatchService.CheckDesktopSessionUserMatch();
        Assert.True(mismatchResult.IsMismatch);
        Assert.Contains("desktop-user", mismatchResult.WarningMessage);
    }

    [Theory]
    [InlineData("http://192.168.1.50:8080/dashboard")]
    [InlineData("https://localhost:8443/app?tab=1")]
    public void DeElevatedLauncher_AllowsValidHttpAndHttpsUrls_AndUsesShellTokenWhenElevated(string url)
    {
        FakeElevationService elevation = new(isElevated: true);
        RecordingStarter starter = new();
        DeElevatedProcessLauncher launcher = new(elevation, starter);

        launcher.LaunchUrl(url);

        Assert.Single(starter.ShellTokenRequests);
        Assert.Empty(starter.DirectRequests);
        Assert.EndsWith("explorer.exe", starter.ShellTokenRequests[0].FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(url, starter.ShellTokenRequests[0].Arguments);
    }

    [Fact]
    public void DeElevatedLauncher_UsesDirectStartWhenNotElevated()
    {
        FakeElevationService elevation = new(isElevated: false);
        RecordingStarter starter = new();
        DeElevatedProcessLauncher launcher = new(elevation, starter);

        launcher.LaunchUrl("http://127.0.0.1:3000/");

        Assert.Single(starter.DirectRequests);
        Assert.Empty(starter.ShellTokenRequests);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://localhost:8080/foo\"bar")]
    [InlineData("not-a-url")]
    public void DeElevatedLauncher_RejectsUnsafeOrNonHttpUrls(string invalidUrl)
    {
        FakeElevationService elevation = new(isElevated: true);
        RecordingStarter starter = new();
        DeElevatedProcessLauncher launcher = new(elevation, starter);

        Assert.Throws<ArgumentException>(() => launcher.LaunchUrl(invalidUrl));
        Assert.Empty(starter.ShellTokenRequests);
        Assert.Empty(starter.DirectRequests);
    }

    private sealed class FakeElevationService(bool isElevated) : IElevationService
    {
        public bool IsElevated() => isElevated;

        public UserIdentityInfo GetCurrentUser()
            => new(@"DOMAIN\user", "S-1-5-21-1-2-3-1000", isElevated, false);

        public DesktopSessionCheckResult CheckDesktopSessionUserMatch()
            => new(false, @"DOMAIN\user", @"DOMAIN\user", null);
    }

    private sealed class RecordingStarter : IShellTokenProcessStarter
    {
        public List<DeElevatedLaunchRequest> DirectRequests { get; } = [];
        public List<DeElevatedLaunchRequest> ShellTokenRequests { get; } = [];

        public void StartDirect(DeElevatedLaunchRequest request) => DirectRequests.Add(request);
        public void StartWithShellToken(DeElevatedLaunchRequest request) => ShellTokenRequests.Add(request);
    }
}
