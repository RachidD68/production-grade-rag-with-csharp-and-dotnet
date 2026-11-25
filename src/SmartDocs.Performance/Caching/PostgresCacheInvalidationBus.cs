using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace SmartDocs.Performance.Caching;

/// <summary>
/// A cache-invalidation bus over PostgreSQL <c>LISTEN/NOTIFY</c>: a publish is one
/// <c>SELECT pg_notify(channel, payload)</c>, and every instance that runs this bus as a
/// hosted service holds one connection that listens on the channel and hands each
/// notification to its subscribers.
/// </summary>
/// <remarks>
/// <para>
/// <b>Delivery.</b> PostgreSQL delivers a notification to every session listening on the
/// channel when the sending transaction commits, the sender's own listener included (the
/// relay drops its own echoes by origin). A notification sent while a listener is
/// disconnected is lost, so after every reconnect the bus delivers a local
/// <see cref="CacheInvalidationKind.Resync"/> message and each subscriber evicts every
/// entry it tracks: a missed message costs cache misses, never a stale answer.
/// </para>
/// <para>
/// <b>Payload.</b> PostgreSQL limits a payload to under 8000 bytes; a larger document
/// message is sent without its superseded storage keys (see
/// <see cref="CacheInvalidationMessage.ToWire"/>), which every instance still evicts by
/// (tenant, document). A payload that does not parse is logged and skipped.
/// </para>
/// </remarks>
public sealed partial class PostgresCacheInvalidationBus : ICacheInvalidationBus, IHostedService, IAsyncDisposable, IDisposable
{
    /// <summary>The default channel, <c>smartdocs_cache_invalidation</c>.</summary>
    public const string DefaultChannel = "smartdocs_cache_invalidation";

    /// <summary>The largest payload sent, in UTF-8 bytes (PostgreSQL's limit is 8000 by default).</summary>
    public const int MaxPayloadBytes = 7900;

    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly ILogger _logger;
    private readonly TimeSpan _reconnectDelay;
    private readonly InProcessCacheInvalidationBus _local = new();
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private int _connections;

    /// <param name="dataSource">The data source of the shared database (caller-owned).</param>
    /// <param name="channel">The channel every instance uses; a PostgreSQL identifier of at most 63 bytes.</param>
    /// <param name="logger">Receives reconnects and unreadable payloads.</param>
    /// <param name="reconnectDelay">The wait before a lost listener reconnects. Default 2 seconds.</param>
    /// <param name="ownsDataSource">True when disposing the bus disposes <paramref name="dataSource"/>.</param>
    public PostgresCacheInvalidationBus(
        NpgsqlDataSource dataSource,
        string channel = DefaultChannel,
        ILogger<PostgresCacheInvalidationBus>? logger = null,
        TimeSpan? reconnectDelay = null,
        bool ownsDataSource = false)
    {
        _ownsDataSource = ownsDataSource;
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        if (Encoding.UTF8.GetByteCount(channel) > 63)
        {
            throw new ArgumentException($"The channel '{channel}' is over 63 bytes, which PostgreSQL would truncate.", nameof(channel));
        }
        _dataSource = dataSource;
        Channel = channel;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _reconnectDelay = reconnectDelay ?? TimeSpan.FromSeconds(2);
    }

    /// <inheritdoc />
    public string Kind => "postgres";

    /// <summary>The <c>LISTEN</c> channel.</summary>
    public string Channel { get; }

    /// <summary>Completes once the listener has run its first <c>LISTEN</c>.</summary>
    public Task Listening => _listening.Task;

    /// <inheritdoc />
    public async ValueTask PublishAsync(CacheInvalidationMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await using var command = _dataSource.CreateCommand(NotifySql);
        command.Parameters.AddWithValue("channel", Channel);
        command.Parameters.AddWithValue("payload", message.ToWire(MaxPayloadBytes));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IDisposable Subscribe(Func<CacheInvalidationMessage, CancellationToken, ValueTask> handler) => _local.Subscribe(handler);

    /// <summary>Start the listener connection (the host calls it at startup).</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loop is not null)
        {
            return Task.CompletedTask;
        }
        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => ListenLoopAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>Stop listening and close the connection.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stop is null || _loop is null)
        {
            return;
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
        _loop = null;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _stop?.Dispose();
        if (_ownsDataSource)
        {
            await _dataSource.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Cancels the listener without waiting for it; prefer <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        _stop?.Cancel();
        _stop?.Dispose();
        if (_ownsDataSource)
        {
            _dataSource.Dispose();
        }
    }

    /// <summary>The publish statement.</summary>
    public const string NotifySql = "SELECT pg_notify(@channel, @payload)";

    /// <summary>The listen statement of <paramref name="channel"/> (a quoted identifier).</summary>
    public static string ListenSql(string channel) => "LISTEN \"" + channel.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private async Task ListenLoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _dataSource.OpenConnectionAsync(stop).ConfigureAwait(false);
                var received = System.Threading.Channels.Channel.CreateUnbounded<string>();
                connection.Notification += (_, e) =>
                {
                    if (string.Equals(e.Channel, Channel, StringComparison.Ordinal))
                    {
                        received.Writer.TryWrite(e.Payload);
                    }
                };
                await using (var listen = new NpgsqlCommand(ListenSql(Channel), connection))
                {
                    await listen.ExecuteNonQueryAsync(stop).ConfigureAwait(false);
                }
                if (Interlocked.Increment(ref _connections) > 1)
                {
                    // Messages sent while the listener was down are gone: evict everything tracked.
                    LogReconnected(_logger, Channel);
                    await _local.PublishAsync(new CacheInvalidationMessage(CacheInvalidationKind.Resync, "listener"), stop).ConfigureAwait(false);
                }
                _listening.TrySetResult();
                var dispatch = DispatchAsync(received.Reader, stop);
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        await connection.WaitAsync(stop).ConfigureAwait(false);
                    }
                }
                finally
                {
                    received.Writer.TryComplete();
                    await dispatch.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or IOException or TimeoutException)
            {
                LogConnectionLost(_logger, ex, Channel);
                try
                {
                    await Task.Delay(_reconnectDelay, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task DispatchAsync(System.Threading.Channels.ChannelReader<string> payloads, CancellationToken stop)
    {
        try
        {
            await foreach (var payload in payloads.ReadAllAsync(stop).ConfigureAwait(false))
            {
                CacheInvalidationMessage message;
                try
                {
                    message = CacheInvalidationMessage.FromWire(payload);
                }
                catch (JsonException ex)
                {
                    LogUnreadable(_logger, ex, Channel);
                    continue;
                }
                try
                {
                    await _local.PublishAsync(message, stop).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One failing eviction must not stop the listener.
                    LogSubscriberFailed(_logger, ex, Channel);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // stopping
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache invalidation listener on '{Channel}' reconnected; evicting every tracked entry.")]
    private static partial void LogReconnected(ILogger logger, string channel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache invalidation listener on '{Channel}' lost its connection; reconnecting.")]
    private static partial void LogConnectionLost(ILogger logger, Exception exception, string channel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped an unreadable cache invalidation payload on '{Channel}'.")]
    private static partial void LogUnreadable(ILogger logger, Exception exception, string channel);

    [LoggerMessage(Level = LogLevel.Error, Message = "A cache invalidation subscriber failed on '{Channel}'.")]
    private static partial void LogSubscriberFailed(ILogger logger, Exception exception, string channel);
}
