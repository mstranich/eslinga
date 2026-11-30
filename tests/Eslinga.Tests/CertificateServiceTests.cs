using System.Security.Cryptography.X509Certificates;
using Eslinga.Core.Engine;
using Eslinga.Tests.TestHelpers;
using Xunit;

namespace Eslinga.Tests;

public sealed class CertificateServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public CertificateServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"eslinga-cert-tests-{Guid.NewGuid():N}");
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
    public void GenerateBundle_CreatesValidCaSignedServerAndClientCertificates()
    {
        MockProcessRunner runner = new();
        WslManager wsl = new(runner);
        CertificateService service = new(wsl, runner, new FakeElevationService());

        MtlsCertificateBundle bundle = service.GenerateBundle(validityDays: 365, keySizeBits: 2048);

        using X509Certificate2 caCert = X509Certificate2.CreateFromPem(bundle.CaCertPem);
        using X509Certificate2 serverCert = X509Certificate2.CreateFromPem(bundle.ServerCertPem, bundle.ServerKeyPem);
        using X509Certificate2 clientCert = X509Certificate2.CreateFromPem(bundle.ClientCertPem, bundle.ClientKeyPem);

        Assert.Equal("CN=bare-wsl-docker-ca", caCert.Subject);
        Assert.Equal("CN=localhost", serverCert.Subject);
        Assert.Equal("CN=dockerd-windows-client", clientCert.Subject);
        Assert.True(serverCert.HasPrivateKey);
        Assert.True(clientCert.HasPrivateKey);

        X509BasicConstraintsExtension? caConstraints = caCert.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
        Assert.NotNull(caConstraints);
        Assert.True(caConstraints.CertificateAuthority);

        X509EnhancedKeyUsageExtension? serverEku = serverCert.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        Assert.NotNull(serverEku);
        Assert.Contains(serverEku.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>(), o => o.Value == "1.3.6.1.5.5.7.3.1");

        X509EnhancedKeyUsageExtension? clientEku = clientCert.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        Assert.NotNull(clientEku);
        Assert.Contains(clientEku.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>(), o => o.Value == "1.3.6.1.5.5.7.3.2");

        X509SubjectAlternativeNameExtension? san = serverCert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        Assert.NotNull(san);
        Assert.Contains("localhost", san.EnumerateDnsNames());
        Assert.Contains(System.Net.IPAddress.Loopback, san.EnumerateIPAddresses());

        Assert.True(VerifyChain(caCert, serverCert));
        Assert.True(VerifyChain(caCert, clientCert));
    }

    [Fact]
    public async Task EnsureCertificatesAsync_GeneratesWritesWindowsClientFilesAndSetsIcacls()
    {
        MockProcessRunner runner = new();
        runner.When(i => i.WslCommand?.Contains("echo ok || echo missing", StringComparison.Ordinal) == true, 0, stdout: "missing");

        WslManager wsl = new(runner);
        CertificateService service = new(wsl, runner, new FakeElevationService());
        string clientDir = Path.Combine(_tempRoot, "certs", "client");

        await service.EnsureCertificatesAsync("bare-docker", clientDir, validityDays: 365);

        Assert.True(File.Exists(Path.Combine(clientDir, "ca.pem")));
        Assert.True(File.Exists(Path.Combine(clientDir, "cert.pem")));
        Assert.True(File.Exists(Path.Combine(clientDir, "key.pem")));

        Assert.Contains(runner.Invocations, i =>
            i.DecodedWslScript?.Contains("/etc/docker/tls/server-cert.pem", StringComparison.Ordinal) == true);
        Assert.Contains(runner.Invocations, i =>
            i.FileName == "icacls.exe" && i.JoinedArguments.Contains(@"TESTPC\tester:(OI)(CI)F", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureCertificatesAsync_ReusesExistingWslCertsWhenWindowsCopyMissing()
    {
        MockProcessRunner runner = new();
        WslManager wsl = new(runner);
        CertificateService seedService = new(wsl, runner, new FakeElevationService());
        MtlsCertificateBundle seeded = seedService.GenerateBundle(validityDays: 365, keySizeBits: 2048);

        runner.When(i => i.WslCommand?.Contains("echo ok || echo missing", StringComparison.Ordinal) == true, 0, stdout: "ok");
        runner.When(i => i.WslCommand == "cat /etc/docker/tls/client/ca.pem", 0, stdout: seeded.CaCertPem);
        runner.When(i => i.WslCommand == "cat /etc/docker/tls/client/cert.pem", 0, stdout: seeded.ClientCertPem);
        runner.When(i => i.WslCommand == "cat /etc/docker/tls/client/key.pem", 0, stdout: seeded.ClientKeyPem);

        string clientDir = Path.Combine(_tempRoot, "certs", "client");
        await seedService.EnsureCertificatesAsync("bare-docker", clientDir, validityDays: 365);

        Assert.Contains("BEGIN CERTIFICATE", await File.ReadAllTextAsync(Path.Combine(clientDir, "ca.pem")));
        Assert.Contains("BEGIN PRIVATE KEY", await File.ReadAllTextAsync(Path.Combine(clientDir, "key.pem")));
        Assert.DoesNotContain(runner.Invocations, i => i.DecodedWslScript?.Contains("rm -rf /etc/docker/tls", StringComparison.Ordinal) == true);
    }

    private static bool VerifyChain(X509Certificate2 caCert, X509Certificate2 leafCert)
    {
        using X509Chain chain = new();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(caCert);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leafCert);
    }
}
