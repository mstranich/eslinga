using System.Runtime.CompilerServices;
using Eslinga.Core.Logging;

namespace Eslinga.Core.Docker;

public enum DockerConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting
}

/// <summary>
/// Resiliency wrapper over <c>GET /events</c> that automatically reconnects with exponential backoff
/// when the Docker Engine restarts or becomes temporarily unreachable.
/// </summary>
public sealed class DockerEventStream
{
    private static readonly TimeSpan DefaultInitialBackoff = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromSeconds(15);

    private readonly IDockerApiClient _client;
    private readonly IEslingaLogger? _logger;
    private readonly TimeSpan _initialBackoff;
    private readonly TimeSpan _maxBackoff;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    public DockerEventStream(
        IDockerApiClient client,
        IEslingaLogger? logger = null,
        TimeSpan? initialBackoff = null,
        TimeSpan? maxBackoff = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger;
        _initialBackoff = initialBackoff ?? DefaultInitialBackoff;
        _maxBackoff = maxBackoff ?? DefaultMaxBackoff;
        _delayAsync = delayAsync ?? Task.Delay;

        if (_initialBackoff <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(initialBackoff), "Initial backoff must be positive.");
        }

        if (_maxBackoff < _initialBackoff)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBackoff), "Maximum backoff cannot be less than initial backoff.");
        }
    }

    public DockerConnectionState State { get; private set; } = DockerConnectionState.Disconnected;

    public event Action<DockerConnectionState>? ConnectionStateChanged;

    public async IAsyncEnumerable<DockerEventDto> WatchAsync(
        IReadOnlyCollection<string>? containerActions = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        TimeSpan currentBackoff = _initialBackoff;
        bool hasConnectedBefore = false;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                SetState(hasConnectedBefore ? DockerConnectionState.Reconnecting : DockerConnectionState.Connecting);

                IAsyncEnumerator<DockerEventDto>? enumerator = null;
                Exception? connectionError = null;
                bool streamEndedNormally = false;

                try
                {
                    bool pingOk = await _client.PingAsync(cancellationToken).ConfigureAwait(false);
                    if (!pingOk)
                    {
                        throw new IOException("Docker daemon ping returned non-OK status.");
                    }

                    hasConnectedBefore = true;
                    currentBackoff = _initialBackoff;
                    SetState(DockerConnectionState.Connected);

                    enumerator = _client.StreamEventsOnceAsync(containerActions, cancellationToken)
                        .GetAsyncEnumerator(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }
                catch (Exception ex)
                {
                    connectionError = ex;
                }

                if (enumerator is not null)
                {
                    try
                    {
                        while (!cancellationToken.IsCancellationRequested)
                        {
                            DockerEventDto? current = null;
                            bool moved = false;
                            try
                            {
                                moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                                if (moved)
                                {
                                    current = enumerator.Current;
                                }
                                else
                                {
                                    streamEndedNormally = true;
                                }
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                yield break;
                            }
                            catch (Exception ex)
                            {
                                connectionError = ex;
                            }

                            if (connectionError is not null || !moved)
                            {
                                break;
                            }

                            if (current is not null)
                            {
                                yield return current;
                            }
                        }
                    }
                    finally
                    {
                        await enumerator.DisposeAsync().ConfigureAwait(false);
                    }
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }

                if (connectionError is not null)
                {
                    _logger?.Warning(
                        LogChannel.App,
                        "docker-events",
                        $"Docker event stream disconnected ({connectionError.Message}); retrying in {currentBackoff.TotalMilliseconds:F0} ms.");
                }
                else if (streamEndedNormally)
                {
                    _logger?.Warning(
                        LogChannel.App,
                        "docker-events",
                        $"Docker event stream closed by daemon; reconnecting in {currentBackoff.TotalMilliseconds:F0} ms.");
                }

                SetState(DockerConnectionState.Reconnecting);

                try
                {
                    await _delayAsync(currentBackoff, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }

                long nextTicks = currentBackoff.Ticks * 2;
                currentBackoff = nextTicks > _maxBackoff.Ticks || nextTicks <= 0
                    ? _maxBackoff
                    : TimeSpan.FromTicks(nextTicks);
            }
        }
        finally
        {
            SetState(DockerConnectionState.Disconnected);
        }
    }

    private void SetState(DockerConnectionState nextState)
    {
        if (State == nextState)
        {
            return;
        }

        State = nextState;
        ConnectionStateChanged?.Invoke(nextState);
    }
}
