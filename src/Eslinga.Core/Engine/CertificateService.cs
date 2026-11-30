using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Eslinga.Core.Processes;
using Eslinga.Core.Security;

namespace Eslinga.Core.Engine;

public sealed record MtlsCertificateBundle(
    string CaCertPem,
    string CaKeyPem,
    string ServerCertPem,
    string ServerKeyPem,
    string ClientCertPem,
    string ClientKeyPem);

public interface ICertificateService
{
    MtlsCertificateBundle GenerateBundle(int validityDays, int keySizeBits = 4096);
    Task EnsureCertificatesAsync(
        string distributionName,
        string clientCertDirectory,
        int validityDays,
        string? currentUserIdentity = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Generates mTLS CA, server, and client X.509 certificates natively in C# and deploys them to WSL and Windows.
/// </summary>
public sealed class CertificateService : ICertificateService
{
    private static readonly Oid ServerAuthOid = new("1.3.6.1.5.5.7.3.1", "Server Authentication");
    private static readonly Oid ClientAuthOid = new("1.3.6.1.5.5.7.3.2", "Client Authentication");
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IWslManager _wsl;
    private readonly IProcessRunner _processRunner;
    private readonly IElevationService _elevationService;

    public CertificateService(
        IWslManager wsl,
        IProcessRunner processRunner,
        IElevationService? elevationService = null)
    {
        _wsl = wsl ?? throw new ArgumentNullException(nameof(wsl));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _elevationService = elevationService ?? new ElevationService();
    }

    public MtlsCertificateBundle GenerateBundle(int validityDays, int keySizeBits = 4096)
    {
        if (validityDays <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(validityDays), "Certificate validity days must be positive.");
        }

        if (keySizeBits < 2048)
        {
            throw new ArgumentOutOfRangeException(nameof(keySizeBits), "RSA key size must be at least 2048 bits.");
        }

        DateTimeOffset notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        DateTimeOffset notAfter = DateTimeOffset.UtcNow.AddDays(validityDays);

        using RSA caRsa = RSA.Create(keySizeBits);
        CertificateRequest caRequest = new(
            "CN=bare-wsl-docker-ca",
            caRsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        caRequest.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        caRequest.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(caRequest.PublicKey, critical: false));

        using X509Certificate2 caCert = caRequest.CreateSelfSigned(notBefore, notAfter);
        string caCertPem = caCert.ExportCertificatePem();
        string caKeyPem = caRsa.ExportPkcs8PrivateKeyPem();

        (string serverCertPem, string serverKeyPem) = CreateLeafCertificate(
            subjectName: "CN=localhost",
            caCert: caCert,
            notBefore: notBefore,
            notAfter: notAfter,
            keySizeBits: keySizeBits,
            extendedKeyUsageOid: ServerAuthOid,
            includeLocalhostSan: true);

        (string clientCertPem, string clientKeyPem) = CreateLeafCertificate(
            subjectName: "CN=dockerd-windows-client",
            caCert: caCert,
            notBefore: notBefore,
            notAfter: notAfter,
            keySizeBits: keySizeBits,
            extendedKeyUsageOid: ClientAuthOid,
            includeLocalhostSan: false);

        return new MtlsCertificateBundle(
            CaCertPem: caCertPem,
            CaKeyPem: caKeyPem,
            ServerCertPem: serverCertPem,
            ServerKeyPem: serverKeyPem,
            ClientCertPem: clientCertPem,
            ClientKeyPem: clientKeyPem);
    }

    public async Task EnsureCertificatesAsync(
        string distributionName,
        string clientCertDirectory,
        int validityDays,
        string? currentUserIdentity = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientCertDirectory);

        string fullClientDir = Path.GetFullPath(clientCertDirectory);
        Directory.CreateDirectory(fullClientDir);

        string status = await _wsl.RunCommandOutputAsync(
            distributionName,
            "test -s /etc/docker/tls/ca-key.pem && test -s /etc/docker/tls/server-key.pem && test -s /etc/docker/tls/client/key.pem && echo ok || echo missing",
            allowFailure: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        string caPath = Path.Combine(fullClientDir, "ca.pem");
        string certPath = Path.Combine(fullClientDir, "cert.pem");
        string keyPath = Path.Combine(fullClientDir, "key.pem");

        if (!string.Equals(status, "ok", StringComparison.Ordinal))
        {
            MtlsCertificateBundle bundle = GenerateBundle(validityDays);

            string script = BuildInstallWslCertsScript(bundle);
            await _wsl.RunScriptAsync(distributionName, script, cancellationToken: cancellationToken).ConfigureAwait(false);

            await File.WriteAllTextAsync(caPath, EnsureTrailingNewline(bundle.CaCertPem), Utf8NoBom, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(certPath, EnsureTrailingNewline(bundle.ClientCertPem), Utf8NoBom, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(keyPath, EnsureTrailingNewline(bundle.ClientKeyPem), Utf8NoBom, cancellationToken).ConfigureAwait(false);
        }
        else if (!File.Exists(caPath) || !File.Exists(certPath) || !File.Exists(keyPath))
        {
            string caPem = await _wsl.RunCommandOutputAsync(distributionName, "cat /etc/docker/tls/client/ca.pem", cancellationToken: cancellationToken).ConfigureAwait(false);
            string certPem = await _wsl.RunCommandOutputAsync(distributionName, "cat /etc/docker/tls/client/cert.pem", cancellationToken: cancellationToken).ConfigureAwait(false);
            string keyPem = await _wsl.RunCommandOutputAsync(distributionName, "cat /etc/docker/tls/client/key.pem", cancellationToken: cancellationToken).ConfigureAwait(false);

            await File.WriteAllTextAsync(caPath, EnsureTrailingNewline(caPem), Utf8NoBom, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(certPath, EnsureTrailingNewline(certPem), Utf8NoBom, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(keyPath, EnsureTrailingNewline(keyPem), Utf8NoBom, cancellationToken).ConfigureAwait(false);
        }

        string identity = string.IsNullOrWhiteSpace(currentUserIdentity)
            ? _elevationService.GetCurrentUser().AccountName
            : currentUserIdentity;

        ProcessRunResult icaclsResult = await _processRunner.RunAsync(new ProcessRunRequest
        {
            FileName = "icacls.exe",
            Arguments = [fullClientDir, "/inheritance:r", "/grant:r", $"{identity}:(OI)(CI)F"]
        }, cancellationToken).ConfigureAwait(false);

        if (!icaclsResult.Succeeded)
        {
            throw new InvalidOperationException(
                $"Could not restrict NTFS permissions for '{fullClientDir}': {icaclsResult.StandardError.Trim()}");
        }
    }

    private static (string CertPem, string KeyPem) CreateLeafCertificate(
        string subjectName,
        X509Certificate2 caCert,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        int keySizeBits,
        Oid extendedKeyUsageOid,
        bool includeLocalhostSan)
    {
        using RSA key = RSA.Create(keySizeBits);
        CertificateRequest request = new(
            subjectName,
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: false));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension([extendedKeyUsageOid], critical: false));
        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        if (includeLocalhostSan)
        {
            SubjectAlternativeNameBuilder sanBuilder = new();
            sanBuilder.AddDnsName("localhost");
            sanBuilder.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(sanBuilder.Build());
        }

        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        if (serial[0] == 0)
        {
            serial[0] = 1;
        }

        using X509Certificate2 signedCert = request.Create(caCert, notBefore, notAfter, serial);
        return (signedCert.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }

    private static string BuildInstallWslCertsScript(MtlsCertificateBundle bundle)
    {
        string caCertB64 = ToBase64(bundle.CaCertPem);
        string caKeyB64 = ToBase64(bundle.CaKeyPem);
        string serverCertB64 = ToBase64(bundle.ServerCertPem);
        string serverKeyB64 = ToBase64(bundle.ServerKeyPem);
        string clientCertB64 = ToBase64(bundle.ClientCertPem);
        string clientKeyB64 = ToBase64(bundle.ClientKeyPem);

        return $"""
            set -eu
            rm -rf /etc/docker/tls
            mkdir -p /etc/docker/tls/client
            printf '%s' '{caCertB64}' | base64 -d > /etc/docker/tls/ca.pem
            printf '%s' '{caKeyB64}' | base64 -d > /etc/docker/tls/ca-key.pem
            printf '%s' '{serverCertB64}' | base64 -d > /etc/docker/tls/server-cert.pem
            printf '%s' '{serverKeyB64}' | base64 -d > /etc/docker/tls/server-key.pem
            printf '%s' '{caCertB64}' | base64 -d > /etc/docker/tls/client/ca.pem
            printf '%s' '{clientCertB64}' | base64 -d > /etc/docker/tls/client/cert.pem
            printf '%s' '{clientKeyB64}' | base64 -d > /etc/docker/tls/client/key.pem
            chmod 0644 /etc/docker/tls/ca.pem /etc/docker/tls/server-cert.pem /etc/docker/tls/client/ca.pem /etc/docker/tls/client/cert.pem
            chmod 0600 /etc/docker/tls/ca-key.pem /etc/docker/tls/server-key.pem /etc/docker/tls/client/key.pem
            """;
    }

    private static string ToBase64(string pem)
        => Convert.ToBase64String(Utf8NoBom.GetBytes(EnsureTrailingNewline(pem)));

    private static string EnsureTrailingNewline(string text)
    {
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
        return normalized + "\n";
    }
}
