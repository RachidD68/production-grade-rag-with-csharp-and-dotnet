using SmartDocs.Core.Authorization;

namespace SmartDocs.Api.Composition;

/// <summary>
/// Begins the request's <see cref="RetrievalContext"/> around the rest of the pipeline:
/// <c>await using</c> of <see cref="IRetrievalScopeFactory.BeginAsync"/> with the
/// authenticated principal and <see cref="HttpContext.TraceIdentifier"/>. Every
/// retrieval, cache, citation and audit step below reads the context from the ambient
/// accessor; nothing reads the principal again.
/// </summary>
/// <remarks>
/// <para>
/// It runs after <c>UseAuthentication</c> and <c>UseAuthorization</c>, and only for
/// endpoints marked with <see cref="NamedCompositionExtensions.RequireRetrievalScope{TBuilder}"/>,
/// so health probes never resolve entitlements or the active generation.
/// </para>
/// <para>
/// A principal the factory refuses (anonymous, no tenant or subject claim, unknown or
/// disabled in the entitlement source) gets <c>403</c> and the endpoint never runs:
/// there is no anonymous fallback scope. The SSE endpoint streams inside the scope, so
/// the stream is retrieved under the same context as the one-shot answer.
/// </para>
/// </remarks>
/// <param name="next">The rest of the pipeline.</param>
public sealed partial class RetrievalScopeMiddleware(RequestDelegate next)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));

    /// <summary>Run <paramref name="context"/> inside its retrieval scope.</summary>
    /// <param name="context">The request.</param>
    /// <param name="scopes">The composition's scope factory.</param>
    /// <param name="logger">Receives the refusals (never the claims).</param>
    public async Task InvokeAsync(HttpContext context, IRetrievalScopeFactory scopes, ILogger<RetrievalScopeMiddleware> logger)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(scopes);
        if (context.GetEndpoint()?.Metadata.GetMetadata<RetrievalScopeMetadata>() is null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        RetrievalScope scope;
        try
        {
            scope = await scopes.BeginAsync(context.User, context.TraceIdentifier, context.RequestAborted).ConfigureAwait(false);
        }
        catch (RetrievalContextRequiredException)
        {
            Log.Refused(logger, context.TraceIdentifier, context.User.Identity?.IsAuthenticated == true);
            await Results.Problem(
                title: "No retrieval context",
                detail: "The caller has no tenant, or is not entitled in this tenant; access is denied by default.",
                statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await using (scope.ConfigureAwait(false))
        {
            await _next(context).ConfigureAwait(false);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information,
            Message = "Request {RequestId} refused: no retrieval context (authenticated: {Authenticated}).")]
        public static partial void Refused(ILogger logger, string requestId, bool authenticated);
    }
}

/// <summary>Endpoint metadata: the endpoint runs inside a <see cref="RetrievalScope"/>.</summary>
internal sealed class RetrievalScopeMetadata
{
    public static RetrievalScopeMetadata Instance { get; } = new();
}
