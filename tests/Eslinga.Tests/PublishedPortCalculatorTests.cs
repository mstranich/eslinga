using Eslinga.Core.Docker;
using Eslinga.Core.Networking;
using Xunit;

namespace Eslinga.Tests;

public sealed class PublishedPortCalculatorTests
{
    [Fact]
    public void ComputeEligiblePorts_IncludesAllInterfacesTcpAndUdp_ExcludesPrivateLoopbackAndIpv6()
    {
        DockerContainerSummaryDto[] containers =
        [
            new(
                Id: "c1",
                Names: ["/transmission"],
                Image: "linuxserver/transmission",
                ImageId: "sha256:1",
                Command: "/init",
                Created: 1,
                State: "running",
                Status: "Up 5m",
                Ports:
                [
                    new DockerPortDto("0.0.0.0", 9091, 9091, "tcp"),
                    new DockerPortDto("0.0.0.0", 51413, 51413, "tcp"),
                    new DockerPortDto("0.0.0.0", 51413, 51413, "udp"),
                    new DockerPortDto("127.0.0.1", 5055, 5055, "tcp"),
                    new DockerPortDto("::1", 5056, 5056, "tcp"),
                    new DockerPortDto("::", 8081, 8081, "tcp"),
                    new DockerPortDto("192.168.1.10", 8082, 8082, "tcp"),
                    new DockerPortDto(null, 8080, 8080, "TCP"),
                    new DockerPortDto("0.0.0.0", 6000, null, "tcp"),
                    new DockerPortDto("0.0.0.0", 7000, 7000, "sctp")
                ],
                Labels: null,
                Mounts: null),
            new(
                Id: "c2",
                Names: ["/stopped-web"],
                Image: "nginx",
                ImageId: "sha256:2",
                Command: "nginx",
                Created: 1,
                State: "exited",
                Status: "Exited (0)",
                Ports:
                [
                    new DockerPortDto("0.0.0.0", 80, 8888, "tcp")
                ],
                Labels: null,
                Mounts: null)
        ];

        IReadOnlyList<DesiredLanPort> eligible = PublishedPortCalculator.ComputeEligiblePorts(containers);

        Assert.Equal(4, eligible.Count);
        Assert.Collection(
            eligible,
            p =>
            {
                Assert.Equal(new LanPortKey(8080, LanProtocol.Tcp), p.Key);
                Assert.Equal("transmission", p.ContainerName);
            },
            p => Assert.Equal(new LanPortKey(9091, LanProtocol.Tcp), p.Key),
            p => Assert.Equal(new LanPortKey(51413, LanProtocol.Tcp), p.Key),
            p => Assert.Equal(new LanPortKey(51413, LanProtocol.Udp), p.Key));
    }

    [Fact]
    public void ComputeEligiblePorts_DeduplicatesByPortAndProtocol_AndSortsDeterministically()
    {
        DockerContainerSummaryDto[] containers =
        [
            new(
                Id: "c1",
                Names: ["/first"],
                Image: "img",
                ImageId: "1",
                Command: "cmd",
                Created: 1,
                State: "running",
                Status: "Up",
                Ports:
                [
                    new DockerPortDto("0.0.0.0", 80, 8080, "udp"),
                    new DockerPortDto("0.0.0.0", 80, 8080, "tcp")
                ],
                Labels: null,
                Mounts: null),
            new(
                Id: "c2",
                Names: ["/second"],
                Image: "img",
                ImageId: "2",
                Command: "cmd",
                Created: 2,
                State: "running",
                Status: "Up",
                Ports:
                [
                    new DockerPortDto("0.0.0.0", 80, 8080, "tcp")
                ],
                Labels: null,
                Mounts: null)
        ];

        IReadOnlyList<DesiredLanPort> eligible = PublishedPortCalculator.ComputeEligiblePorts(containers);

        Assert.Equal(2, eligible.Count);
        Assert.Equal(new LanPortKey(8080, LanProtocol.Tcp), eligible[0].Key);
        Assert.Equal("first", eligible[0].ContainerName);
        Assert.Equal(new LanPortKey(8080, LanProtocol.Udp), eligible[1].Key);
    }

    [Theory]
    [InlineData("0.0.0.0", 8080, "192.168.1.2", PortBindScope.Lan, "192.168.1.2", "192.168.1.2:8080")]
    [InlineData("::", 8080, "192.168.1.2", PortBindScope.Lan, "192.168.1.2", "192.168.1.2:8080")]
    [InlineData(null, 8080, "192.168.1.2", PortBindScope.Lan, "192.168.1.2", "192.168.1.2:8080")]
    [InlineData("127.0.0.1", 9117, "192.168.1.2", PortBindScope.Local, "127.0.0.1", "127.0.0.1:9117")]
    [InlineData("localhost", 9117, "192.168.1.2", PortBindScope.Local, "127.0.0.1", "127.0.0.1:9117")]
    [InlineData("::1", 9117, "192.168.1.2", PortBindScope.Local, "127.0.0.1", "127.0.0.1:9117")]
    [InlineData("192.168.1.50", 9091, "192.168.1.2", PortBindScope.Lan, "192.168.1.50", "192.168.1.50:9091")]
    public void PortEndpointClassifier_ResolveEndpoint_MapsWildcardLoopbackAndExplicitIps(
        string? rawHostIp,
        int publicPort,
        string? lanAddress,
        PortBindScope expectedScope,
        string expectedHost,
        string expectedHostPort)
    {
        ResolvedPortEndpoint resolved = PortEndpointClassifier.ResolveEndpoint(rawHostIp, publicPort, lanAddress);

        Assert.Equal(expectedScope, resolved.Scope);
        Assert.Equal(expectedHost, resolved.Host);
        Assert.Equal(expectedHostPort, resolved.HostPort);
    }

    [Theory]
    [InlineData(80, 8080, "tcp", true)]
    [InlineData(443, 8443, "tcp", true)]
    [InlineData(9091, 9091, "tcp", true)]
    [InlineData(9117, 9117, "tcp", true)]
    [InlineData(51413, 51413, "tcp", false)]
    [InlineData(5432, 5432, "tcp", false)]
    [InlineData(3306, 3306, "tcp", false)]
    [InlineData(6379, 6379, "tcp", false)]
    [InlineData(22, 2222, "tcp", false)]
    [InlineData(80, 10080, "tcp", false)]
    [InlineData(51413, 51413, "udp", false)]
    public void PortEndpointClassifier_IsHttpBrowserCandidate_FiltersNonHttpAndUnsafePorts(
        int privatePort,
        int publicPort,
        string protocol,
        bool expected)
    {
        Assert.Equal(expected, PortEndpointClassifier.IsHttpBrowserCandidate(privatePort, publicPort, protocol));
    }
}
