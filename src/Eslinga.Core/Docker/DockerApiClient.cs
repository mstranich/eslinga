using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Eslinga.Core.Logging;

namespace Eslinga.Core.Docker;

public interface IDockerApiClient : IDisposable
{
    Task<bool> PingAsync(CancellationToken cancellationToken = default);
    Task<DockerVersionDto> GetVersionAsync(CancellationToken cancellationToken = default);
    Task<DockerInfoDto> GetInfoAsync(CancellationToken cancellationToken = default);
    Task<DockerEngineStatus> GetEngineStatusAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DockerContainerSummaryDto>> ListContainersAsync(bool all = true, CancellationToken cancellationToken = default);
    Task<DockerContainerInspectDto> InspectContainerAsync(string containerId, CancellationToken cancellationToken = default);
    Task StartContainerAsync(string containerId, CancellationToken cancellationToken = default);
    Task StopContainerAsync(string containerId, int? timeoutSeconds = null, CancellationToken cancellationToken = default);
    Task RestartContainerAsync(string containerId, int? timeoutSeconds = null, CancellationToken cancellationToken = default);
    Task PauseContainerAsync(string containerId, CancellationToken cancellationToken = default);
    Task UnpauseContainerAsync(string containerId, CancellationToken cancellationToken = default);
    Task RemoveContainerAsync(string containerId, bool force = false, bool removeVolumes = false, CancellationToken cancellationToken = default);
    IAsyncEnumerable<DockerEventDto> StreamEventsOnceAsync(IReadOnlyCollection<string>? containerActions = null, CancellationToken cancellationToken = default);
    IAsyncEnumerable<DockerLogEntry> StreamContainerLogsAsync(string containerId, DockerLogOptions? options = null, bool? isTty = null, CancellationToken cancellationToken = default);
    IAsyncEnumerable<DockerContainerStatsSample> StreamContainerStatsAsync(string containerId, bool stream = true, CancellationToken cancellationToken = default);
}

/// <summary>
/// Native mTLS Docker Engine HTTP API client built on <see cref="HttpClient"/> and trim-safe source-generated JSON.
/// </summary>
public sealed class DockerApiClient : IDockerApiClient
{
    public static readonly string[] DefaultContainerEventActions =
    [
        "start",
        "stop",
        "die",
        "destroy",
        "pause",
        "unpause",
        "health_status"
    ];

    private const string RawStreamMediaType = "application/vnd.docker.raw-stream";

    private readonly DockerMtlsHandlerBundle? _handlerBundle;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _requestTimeout;
    private readonly IEslingaLogger? _logger;
    private bool _disposed;

    public DockerApiClient(DockerClientOptions options, IEslingaLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _handlerBundle = DockerMtlsHandlerFactory.Create(options);
        _httpClient = new HttpClient(_handlerBundle.Handler, disposeHandler: false)
        {
            BaseAddress = options.BaseAddress,
            Timeout = Timeout.InfiniteTimeSpan
        };
        _requestTimeout = options.RequestTimeout;
        _logger = logger;
    }

    public DockerApiClient(
        HttpMessageHandler handler,
        Uri baseAddress,
        TimeSpan? requestTimeout = null,
        IEslingaLogger? logger = null,
        bool disposeHandler = true)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(baseAddress);

        _httpClient = new HttpClient(handler, disposeHandler)
        {
            BaseAddress = baseAddress,
            Timeout = Timeout.InfiniteTimeSpan
        };
        _requestTimeout = requestTimeout ?? DockerClientOptions.DefaultRequestTimeout;
        _logger = logger;
    }

    public async Task<bool> PingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using CancellationTokenSource timeoutCts = CreateTimeoutCts(cancellationToken);
        using HttpResponseMessage response = await _httpClient.GetAsync("/_ping", timeoutCts.Token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "/_ping", timeoutCts.Token).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        return string.Equals(body.Trim(), "OK", StringComparison.OrdinalIgnoreCase);
    }

    public Task<DockerVersionDto> GetVersionAsync(CancellationToken cancellationToken = default)
        => GetJsonAsync("/version", DockerJsonContext.Default.DockerVersionDto, cancellationToken);

    public Task<DockerInfoDto> GetInfoAsync(CancellationToken cancellationToken = default)
        => GetJsonAsync("/info", DockerJsonContext.Default.DockerInfoDto, cancellationToken);

    public async Task<DockerEngineStatus> GetEngineStatusAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Stopwatch sw = Stopwatch.StartNew();
        DateTimeOffset checkedAt = DateTimeOffset.UtcNow;

        try
        {
            bool ok = await PingAsync(cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                sw.Stop();
                return UnavailableStatus("Docker daemon ping did not return OK.", sw.Elapsed, checkedAt);
            }

            DockerVersionDto version = await GetVersionAsync(cancellationToken).ConfigureAwait(false);
            DockerInfoDto info = await GetInfoAsync(cancellationToken).ConfigureAwait(false);
            sw.Stop();

            return new DockerEngineStatus(
                IsAvailable: true,
                ErrorMessage: null,
                Latency: sw.Elapsed,
                DockerVersion: version.Version ?? info.ServerVersion,
                ApiVersion: version.ApiVersion,
                KernelVersion: info.KernelVersion ?? version.KernelVersion,
                OperatingSystem: info.OperatingSystem ?? version.Os,
                Architecture: info.Architecture ?? version.Arch,
                ContainersTotal: info.Containers,
                ContainersRunning: info.ContainersRunning,
                ContainersPaused: info.ContainersPaused,
                ContainersStopped: info.ContainersStopped,
                ImagesCount: info.Images,
                CpuCount: info.CpuCount,
                MemoryTotalBytes: info.MemoryTotalBytes,
                DockerRootDir: info.DockerRootDir,
                CheckedAt: checkedAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or DockerApiException or IOException or OperationCanceledException or JsonException)
        {
            sw.Stop();
            _logger?.Debug(LogChannel.App, "docker-api", $"Docker engine unavailable: {ex.Message}");
            return UnavailableStatus(ex.Message, sw.Elapsed, checkedAt);
        }
    }

    public async Task<IReadOnlyList<DockerContainerSummaryDto>> ListContainersAsync(
        bool all = true,
        CancellationToken cancellationToken = default)
    {
        string path = all ? "/containers/json?all=1" : "/containers/json";
        List<DockerContainerSummaryDto> items = await GetJsonAsync(
            path,
            DockerJsonContext.Default.ListDockerContainerSummaryDto,
            cancellationToken).ConfigureAwait(false);
        return items;
    }

    public Task<DockerContainerInspectDto> InspectContainerAsync(
        string containerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
        string path = $"/containers/{Uri.EscapeDataString(containerId)}/json";
        return GetJsonAsync(path, DockerJsonContext.Default.DockerContainerInspectDto, cancellationToken);
    }

    public Task StartContainerAsync(string containerId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
        return PostLifecycleActionAsync(
            $"/containers/{Uri.EscapeDataString(containerId)}/start",
            allowNotModified: true,
            cancellationToken);
    }

    public Task StopContainerAsync(
        string containerId,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
        string path = timeoutSeconds.HasValue
            ? $"/containers/{Uri.EscapeDataString(containerId)}/stop?t={timeoutSeconds.Value.ToString(CultureInfo.InvariantCulture)}"
            : $"/containers/{Uri.EscapeDataString(containerId)}/stop";
        return PostLifecycleActionAsync(path, allowNotModified: true, cancellationToken);
    }

    public Task RestartContainerAsync(
        string containerId,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
        string path = timeoutSeconds.HasValue
            ? $"/containers/{Uri.EscapeDataString(containerId)}/restart?t={timeoutSeconds.Value.ToString(CultureInfo.InvariantCulture)}"
            : $"/containers/{Uri.EscapeDataString(containerId)}/restart";
        return PostLifecycleActionAsync(path, allowNotModified: false, cancellationToken);
    }

    public Task PauseContainerAsync(string containerId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
        return PostLifecycleActionAsync(
            $"/containers/{Uri.EscapeDataString(containerId)}/pause",
            allowNotModified: false,
            cancellationToken);
    }

    public Task UnpauseContainerAsync(string containerId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
        return PostLifecycleActionAsync(
            $"/containers/{Uri.EscapeDataString(containerId)}/unpause",
            allowNotModified: false,
            cancellationToken);
    }

    public async Task RemoveContainerAsync(
        string containerId,
        bool force = false,
        bool removeVolumes = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        string path = $"/containers/{Uri.EscapeDataString(containerId)}?force={(force ? "1" : "0")}&v={(removeVolumes ? "1" : "0")}";
        using CancellationTokenSource timeoutCts = CreateTimeoutCts(cancellationToken);
        using HttpResponseMessage response = await _httpClient.DeleteAsync(path, timeoutCts.Token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, path, timeoutCts.Token).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<DockerEventDto> StreamEventsOnceAsync(
        IReadOnlyCollection<string>? containerActions = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string[] actions = containerActions is { Count: > 0 }
            ? [.. containerActions]
            : DefaultContainerEventActions;

        Dictionary<string, string[]> filters = new()
        {
            ["type"] = ["container"],
            ["event"] = actions
        };

        string filtersJson = JsonSerializer.Serialize(filters, DockerJsonContext.Default.DictionaryStringStringArray);
        string path = $"/events?filters={Uri.EscapeDataString(filtersJson)}";

        using HttpRequestMessage request = new(HttpMethod.Get, path);
        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using StreamReader reader = new(stream);

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                yield break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            DockerEventDto? evt = JsonSerializer.Deserialize(line, DockerJsonContext.Default.DockerEventDto);
            if (evt is not null)
            {
                yield return evt;
            }
        }
    }

    public async IAsyncEnumerable<DockerLogEntry> StreamContainerLogsAsync(
        string containerId,
        DockerLogOptions? options = null,
        bool? isTty = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        DockerLogOptions opts = options ?? new DockerLogOptions();
        List<string> queryParts =
        [
            $"follow={(opts.Follow ? "1" : "0")}",
            $"stdout={(opts.Stdout ? "1" : "0")}",
            $"stderr={(opts.Stderr ? "1" : "0")}",
            $"timestamps={(opts.Timestamps ? "1" : "0")}"
        ];

        if (opts.Tail.HasValue)
        {
            queryParts.Add($"tail={opts.Tail.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        if (opts.SinceUnixSeconds.HasValue)
        {
            queryParts.Add($"since={opts.SinceUnixSeconds.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        if (opts.UntilUnixSeconds.HasValue)
        {
            queryParts.Add($"until={opts.UntilUnixSeconds.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        string path = $"/containers/{Uri.EscapeDataString(containerId)}/logs?{string.Join('&', queryParts)}";

        using HttpRequestMessage request = new(HttpMethod.Get, path);
        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);

        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        bool useRaw = isTty ?? string.Equals(mediaType, RawStreamMediaType, StringComparison.OrdinalIgnoreCase);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        IAsyncEnumerable<DockerLogEntry> reader = useRaw
            ? DockerMultiplexedLogReader.ReadRawAsync(stream, opts.Timestamps, cancellationToken)
            : DockerMultiplexedLogReader.ReadAsync(stream, opts.Timestamps, cancellationToken);

        await foreach (DockerLogEntry entry in reader.ConfigureAwait(false))
        {
            yield return entry;
        }
    }

    public async IAsyncEnumerable<DockerContainerStatsSample> StreamContainerStatsAsync(
        string containerId,
        bool stream = true,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        string path = $"/containers/{Uri.EscapeDataString(containerId)}/stats?stream={(stream ? "1" : "0")}";
        using HttpRequestMessage request = new(HttpMethod.Get, path);
        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);

        await using Stream bodyStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using StreamReader reader = new(bodyStream);

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                yield break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            DockerStatsDto? stats = JsonSerializer.Deserialize(line, DockerJsonContext.Default.DockerStatsDto);
            if (stats is not null)
            {
                yield return DockerStatsCalculator.Calculate(stats);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
        _handlerBundle?.Dispose();
    }

    private async Task<T> GetJsonAsync<T>(
        string path,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using CancellationTokenSource timeoutCts = CreateTimeoutCts(cancellationToken);
        using HttpResponseMessage response = await _httpClient.GetAsync(path, timeoutCts.Token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, path, timeoutCts.Token).ConfigureAwait(false);

        await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        T? value = await JsonSerializer.DeserializeAsync(stream, jsonTypeInfo, timeoutCts.Token).ConfigureAwait(false);
        if (value is null)
        {
            throw new DockerApiException(
                response.StatusCode,
                path,
                null,
                $"Docker API returned an empty JSON payload for '{path}'.");
        }

        return value;
    }

    private async Task PostLifecycleActionAsync(
        string path,
        bool allowNotModified,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using CancellationTokenSource timeoutCts = CreateTimeoutCts(cancellationToken);
        using HttpResponseMessage response = await _httpClient.PostAsync(path, content: null, timeoutCts.Token).ConfigureAwait(false);
        if (allowNotModified && response.StatusCode == HttpStatusCode.NotModified)
        {
            return;
        }

        await EnsureSuccessAsync(response, path, timeoutCts.Token).ConfigureAwait(false);
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        string requestUri,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? body = null;
        string? dockerMessage = null;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                DockerErrorResponse? error = JsonSerializer.Deserialize(body, DockerJsonContext.Default.DockerErrorResponse);
                dockerMessage = error?.Message;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
            // Keep raw body fallback if the server returned plain text or invalid JSON.
        }

        string detail = !string.IsNullOrWhiteSpace(dockerMessage)
            ? dockerMessage
            : (!string.IsNullOrWhiteSpace(body) ? body.Trim() : response.ReasonPhrase ?? response.StatusCode.ToString());

        throw new DockerApiException(
            response.StatusCode,
            requestUri,
            dockerMessage,
            $"Docker API request '{requestUri}' failed with {(int)response.StatusCode} ({response.StatusCode}): {detail}");
    }

    private CancellationTokenSource CreateTimeoutCts(CancellationToken cancellationToken)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_requestTimeout > TimeSpan.Zero && _requestTimeout != Timeout.InfiniteTimeSpan)
        {
            cts.CancelAfter(_requestTimeout);
        }

        return cts;
    }

    private static DockerEngineStatus UnavailableStatus(string errorMessage, TimeSpan latency, DateTimeOffset checkedAt)
        => new(
            IsAvailable: false,
            ErrorMessage: errorMessage,
            Latency: latency,
            DockerVersion: null,
            ApiVersion: null,
            KernelVersion: null,
            OperatingSystem: null,
            Architecture: null,
            ContainersTotal: 0,
            ContainersRunning: 0,
            ContainersPaused: 0,
            ContainersStopped: 0,
            ImagesCount: 0,
            CpuCount: 0,
            MemoryTotalBytes: 0,
            DockerRootDir: null,
            CheckedAt: checkedAt);
}
