using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Eslinga.Core.Docker;

/// <summary>
/// Owns a configured mTLS <see cref="SocketsHttpHandler"/> and the loaded X.509 certificates for clean disposal.
/// </summary>
public sealed class DockerMtlsHandlerBundle : IDisposable
{
    public DockerMtlsHandlerBundle(
        SocketsHttpHandler handler,
        X509Certificate2 caCertificate,
        X509Certificate2 clientCertificate)
    {
        Handler = handler ?? throw new ArgumentNullException(nameof(handler));
        CaCertificate = caCertificate ?? throw new ArgumentNullException(nameof(caCertificate));
        ClientCertificate = clientCertificate ?? throw new ArgumentNullException(nameof(clientCertificate));
    }

    public SocketsHttpHandler Handler { get; }
    public X509Certificate2 CaCertificate { get; }
    public X509Certificate2 ClientCertificate { get; }

    public void Dispose()
    {
        Handler.Dispose();
        ClientCertificate.Dispose();
        CaCertificate.Dispose();
    }
}

/// <summary>
/// Loads PEM mTLS credentials (<c>ca.pem</c>, <c>cert.pem</c>, <c>key.pem</c>) and constructs a
/// <see cref="SocketsHttpHandler"/> with strict custom CA chain validation.
/// </summary>
public static class DockerMtlsHandlerFactory
{
    public static DockerMtlsHandlerBundle Create(DockerClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        (string caPath, string certPath, string keyPath) = options.GetCertificatePaths();
        return Create(
            caPath,
            certPath,
            keyPath,
            options.StreamConnectTimeout,
            options.PooledConnectionLifetime);
    }

    public static DockerMtlsHandlerBundle Create(
        string caPath,
        string certPath,
        string keyPath,
        TimeSpan connectTimeout,
        TimeSpan pooledConnectionLifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(certPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPath);

        EnsureFileExists(caPath, "CA certificate");
        EnsureFileExists(certPath, "Client certificate");
        EnsureFileExists(keyPath, "Client private key");

        X509Certificate2 caCert = X509CertificateLoader.LoadCertificateFromFile(caPath);
        X509Certificate2? clientCert = null;
        SocketsHttpHandler? handler = null;

        try
        {
            // Persist key material in a PKCS#12 container with UserKeySet so Windows Schannel
            // can perform TLS client authentication without failing on ephemeral PEM keys.
            using X509Certificate2 ephemeral = X509Certificate2.CreateFromPemFile(certPath, keyPath);
            byte[] pfxBytes = ephemeral.Export(X509ContentType.Pkcs12);
            clientCert = X509CertificateLoader.LoadPkcs12(
                pfxBytes,
                password: null,
                keyStorageFlags: X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);

            handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = pooledConnectionLifetime,
                ConnectTimeout = connectTimeout
            };

            handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            handler.SslOptions.ClientCertificates = new X509CertificateCollection { clientCert };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, sslPolicyErrors) =>
                ValidateServerCertificate(caCert, certificate, sslPolicyErrors);

            return new DockerMtlsHandlerBundle(handler, caCert, clientCert);
        }
        catch
        {
            handler?.Dispose();
            clientCert?.Dispose();
            caCert.Dispose();
            throw;
        }
    }

    internal static bool ValidateServerCertificate(
        X509Certificate2 caCertificate,
        X509Certificate? certificate,
        SslPolicyErrors sslPolicyErrors)
    {
        if (certificate is null)
        {
            return false;
        }

        if ((sslPolicyErrors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0)
        {
            return false;
        }

        X509Certificate2? temporaryCert = null;
        try
        {
            X509Certificate2 serverCert;
            if (certificate is X509Certificate2 cert2)
            {
                serverCert = cert2;
            }
            else
            {
                temporaryCert = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                serverCert = temporaryCert;
            }

            using X509Chain chain = new();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(caCertificate);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;

            if (!chain.Build(serverCert) || chain.ChainElements.Count == 0)
            {
                return false;
            }

            X509Certificate2 rootElement = chain.ChainElements[^1].Certificate;
            return string.Equals(rootElement.Thumbprint, caCertificate.Thumbprint, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            temporaryCert?.Dispose();
        }
    }

    private static void EnsureFileExists(string path, string description)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"{description} file not found at '{path}'.", path);
        }
    }
}
