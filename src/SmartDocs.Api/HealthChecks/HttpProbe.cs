using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace SmartDocs.Api.HealthChecks;

/// <summary>How an HTTP probe judges the answer it gets.</summary>
internal enum ProbeAnswer
{
    /// <summary>Only a 2xx means reachable (a real health endpoint, e.g. Qdrant <c>/healthz</c>).</summary>
    SuccessOnly,

    /// <summary>
    /// Any answer below 500 means reachable. For the unauthenticated probes against
    /// Azure services (OpenAI, AI Search, Cosmos, App Configuration, Storage), which
    /// answer 401/403/404 to a GET without a credential: the service is up, auth is
    /// not probed. Even for a required dependency this proves <em>reachability only</em>:
    /// a 4xx (a 404 from a mistyped path, a 400, a 401 from a wrong key) still counts as
    /// Healthy, so readiness does not prove the credentials, the deployment name or the
    /// index name. Those fail on the first real request instead.
    /// </summary>
    AnyAnswerBelow500,
}

/// <summary>
/// Shared offline-safe HTTP reachability probe for the dependency readiness
/// checks (Ch 25). The contract every check shares:
/// <list type="bullet">
///   <item><description>a <em>reachable</em> endpoint is <c>Healthy</c>;</description></item>
///   <item><description>
///     a dependency the composed configuration <em>requires</em> (the LLM, the selected
///     vector backend, a configured Redis) is <c>Unhealthy</c> when it is not configured
///     or does not answer, so <c>/health/ready</c> returns 503 and the platform stops
///     routing to the instance;
///   </description></item>
///   <item><description>
///     an <em>optional</em> dependency (one this host does not compose) is
///     <c>Degraded</c> in both cases, which still answers 200.
///   </description></item>
/// </list>
/// A network exception is caught and mapped, never rethrown, so a down dependency
/// changes the readiness report instead of throwing out of the health pipeline.
/// "Reachable" means the endpoint answered: with <see cref="ProbeAnswer.AnyAnswerBelow500"/>
/// the probe checks reachability, not credentials or a correct deployment or index name.
/// </summary>
internal static class HttpProbe
{
    /// <summary>
    /// GET <paramref name="probeUrl"/> and map the outcome to a health result.
    /// </summary>
    /// <param name="httpClient">The client to probe with (a short timeout is expected from the caller).</param>
    /// <param name="endpoint">The configured base endpoint, or null/blank when unconfigured.</param>
    /// <param name="probeUrl">The absolute URL to GET.</param>
    /// <param name="dependencyName">Human name used in the result description.</param>
    /// <param name="required">Whether the composed configuration needs this dependency to serve traffic.</param>
    /// <param name="answer">How to judge the HTTP answer.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    public static async Task<HealthCheckResult> ProbeAsync(
        HttpClient httpClient,
        string? endpoint,
        string probeUrl,
        string dependencyName,
        bool required,
        ProbeAnswer answer,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return Failed(required, $"{dependencyName} endpoint is not configured.");
        }

        if (!Uri.TryCreate(probeUrl, UriKind.Absolute, out var url))
        {
            return Failed(required, $"{dependencyName} endpoint '{endpoint}' is not an absolute URI.");
        }

        try
        {
            using var response = await httpClient
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return HealthCheckResult.Healthy($"{dependencyName} is reachable.");
            }

            if (answer == ProbeAnswer.AnyAnswerBelow500 && (int)response.StatusCode < 500)
            {
                return HealthCheckResult.Healthy(
                    $"{dependencyName} answered ({(int)response.StatusCode}): reachable, auth not probed.");
            }

            return Failed(required, $"{dependencyName} returned {(int)response.StatusCode}.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The probe's own timeout fired (not the host canceling): the endpoint
            // is configured but did not answer in time.
            return Failed(required, $"{dependencyName} timed out.");
        }
        catch (HttpRequestException ex)
        {
            return Failed(required, $"{dependencyName} is unreachable.", ex);
        }
    }

    /// <summary>Unhealthy for a required dependency, Degraded for an optional one.</summary>
    /// <param name="required">Whether the composed configuration needs the dependency.</param>
    /// <param name="description">What went wrong.</param>
    /// <param name="exception">The underlying failure, if any.</param>
    public static HealthCheckResult Failed(bool required, string description, Exception? exception = null) =>
        required
            ? HealthCheckResult.Unhealthy($"{description} Required by the composed configuration.", exception)
            : HealthCheckResult.Degraded($"{description} Optional in this host.", exception);
}
