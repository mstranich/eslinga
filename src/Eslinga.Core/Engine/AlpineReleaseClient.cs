using System.Text.RegularExpressions;
using Eslinga.Core.Configuration;

namespace Eslinga.Core.Engine;

public sealed record ResolvedAlpineRelease(
    string Version,
    string Branch,
    string RootfsUrl,
    string RootfsSha256);

public interface IAlpineReleaseClient
{
    Task<ResolvedAlpineRelease> ResolveReleaseAsync(AlpineConfig alpine, CancellationToken cancellationToken = default);
    Task DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves Alpine Linux Mini RootFS releases and downloads tarballs with HTTP.
/// </summary>
public sealed partial class HttpAlpineReleaseClient : IAlpineReleaseClient
{
    private readonly HttpClient _httpClient;

    public HttpAlpineReleaseClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient();
    }

    [GeneratedRegex(@"^[A-Fa-f0-9]{64}$")]
    private static partial Regex Sha256Regex();

    public async Task<ResolvedAlpineRelease> ResolveReleaseAsync(AlpineConfig alpine, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alpine);

        if (!string.IsNullOrWhiteSpace(alpine.RootfsUrl) &&
            !string.IsNullOrWhiteSpace(alpine.RootfsSha256) &&
            !string.IsNullOrWhiteSpace(alpine.Version))
        {
            string branch = !string.IsNullOrWhiteSpace(alpine.Branch)
                ? alpine.Branch
                : DeriveBranch(Version.Parse(alpine.Version));

            return new ResolvedAlpineRelease(
                Version: alpine.Version,
                Branch: branch,
                RootfsUrl: alpine.RootfsUrl,
                RootfsSha256: alpine.RootfsSha256.ToUpperInvariant());
        }

        string baseUrl = $"{alpine.Mirror.TrimEnd('/')}/{alpine.ReleaseChannel}/releases/{alpine.Architecture}";
        string listingHtml = await _httpClient.GetStringAsync($"{baseUrl}/", cancellationToken).ConfigureAwait(false);

        Regex pattern = new(
            $@"alpine-minirootfs-(?<version>\d+\.\d+\.\d+)-{Regex.Escape(alpine.Architecture)}\.tar\.gz",
            RegexOptions.IgnoreCase);

        MatchCollection matches = pattern.Matches(listingHtml);
        if (matches.Count == 0)
        {
            throw new InvalidOperationException($"Could not locate the Alpine Mini Root Filesystem at '{baseUrl}/'.");
        }

        Version latest = matches
            .Select(m => Version.Parse(m.Groups["version"].Value))
            .OrderByDescending(v => v)
            .First();

        string versionStr = latest.ToString();
        string fileName = $"alpine-minirootfs-{versionStr}-{alpine.Architecture}.tar.gz";
        string shaUrl = $"{baseUrl}/{fileName}.sha256";
        string shaText = (await _httpClient.GetStringAsync(shaUrl, cancellationToken).ConfigureAwait(false)).Trim();
        string sha256 = shaText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToUpperInvariant() ?? string.Empty;

        if (!Sha256Regex().IsMatch(sha256))
        {
            throw new InvalidOperationException($"The SHA-256 published by Alpine at '{shaUrl}' is invalid: '{shaText}'.");
        }

        return new ResolvedAlpineRelease(
            Version: versionStr,
            Branch: DeriveBranch(latest),
            RootfsUrl: $"{baseUrl}/{fileName}",
            RootfsSha256: sha256);
    }

    public async Task DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        string fullPath = Path.GetFullPath(destinationPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using HttpResponseMessage response = await _httpClient
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using FileStream destination = new(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    private static string DeriveBranch(Version version) => $"v{version.Major}.{version.Minor}";
}
