using System.Net.Sockets;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace SmartDocs.Api.HealthChecks;

/// <summary>
/// Readiness probe for Neo4j (Ch 25) at <c>SmartDocs:Graph:Neo4j:Uri</c>. Bolt is not
/// HTTP, so the probe opens a TCP connection to the URI's host and port (default
/// 7687) and closes it: enough to say the server listens, without the Neo4j driver
/// or a credential. This host composes no graph retriever, so Neo4j is optional:
/// unconfigured or unreachable reads as <c>Degraded</c>, never <c>Unhealthy</c>.
/// </summary>
public sealed class Neo4jHealthCheck : IHealthCheck
{
    private const int DefaultBoltPort = 7687;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    private readonly DependencyEndpointOptions _options;

    /// <summary>Create the probe.</summary>
    /// <param name="options">The configured dependency endpoints.</param>
    public Neo4jHealthCheck(IOptions<DependencyEndpointOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
    }

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var uri = _options.Graph.Neo4j.Uri;
        if (string.IsNullOrWhiteSpace(uri))
        {
            return HealthCheckResult.Degraded("Neo4j is not configured (optional: no graph retriever in this host).");
        }

        if (!Uri.TryCreate(uri.Trim(), UriKind.Absolute, out var bolt) || string.IsNullOrEmpty(bolt.Host))
        {
            return HealthCheckResult.Degraded($"Neo4j URI '{uri}' is not an absolute URI (optional dependency).");
        }

        var port = bolt.IsDefaultPort || bolt.Port <= 0 ? DefaultBoltPort : bolt.Port;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(bolt.Host, port, timeout.Token).ConfigureAwait(false);
            return HealthCheckResult.Healthy("Neo4j accepts connections.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Degraded("Neo4j did not accept a connection in time (optional dependency).");
        }
        catch (SocketException ex)
        {
            return HealthCheckResult.Degraded("Neo4j is unreachable (optional dependency).", ex);
        }
    }
}
