using Eslinga.Core.Configuration;

namespace Eslinga.Core.Docker;

/// <summary>
/// Connection and mTLS configuration options for <see cref="DockerApiClient"/>.
/// </summary>
public sealed record DockerClientOptions(
    Uri BaseAddress,
    string ClientCertificatesDirectory,
    TimeSpan RequestTimeout,
    TimeSpan StreamConnectTimeout,
    TimeSpan PooledConnectionLifetime)
{
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultStreamConnectTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultPooledConnectionLifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Creates options from resolved Eslinga configuration.
    /// </summary>
    public static DockerClientOptions FromConfig(
        EslingaConfig config,
        ResolvedConfigPaths paths,
        TimeSpan? requestTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(paths);

        int tlsPort = config.WindowsCli.TlsPort;
        if (tlsPort is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(config), $"Invalid TLS port: {tlsPort}");
        }

        return new DockerClientOptions(
            BaseAddress: new Uri($"https://127.0.0.1:{tlsPort}/"),
            ClientCertificatesDirectory: paths.ClientCertificates,
            RequestTimeout: requestTimeout ?? DefaultRequestTimeout,
            StreamConnectTimeout: DefaultStreamConnectTimeout,
            PooledConnectionLifetime: DefaultPooledConnectionLifetime);
    }

    /// <summary>
    /// Resolves the PEM file paths (<c>ca.pem</c>, <c>cert.pem</c>, <c>key.pem</c>) inside <see cref="ClientCertificatesDirectory"/>.
    /// </summary>
    public (string CaPath, string CertPath, string KeyPath) GetCertificatePaths()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ClientCertificatesDirectory);

        return (
            Path.Combine(ClientCertificatesDirectory, "ca.pem"),
            Path.Combine(ClientCertificatesDirectory, "cert.pem"),
            Path.Combine(ClientCertificatesDirectory, "key.pem"));
    }

    /// <summary>
    /// Checks whether all required PEM files (<c>ca.pem</c>, <c>cert.pem</c>, <c>key.pem</c>) exist on disk.
    /// </summary>
    public bool CertificatesExist()
    {
        if (string.IsNullOrWhiteSpace(ClientCertificatesDirectory))
        {
            return false;
        }

        (string caPath, string certPath, string keyPath) = GetCertificatePaths();
        return File.Exists(caPath) && File.Exists(certPath) && File.Exists(keyPath);
    }
}
