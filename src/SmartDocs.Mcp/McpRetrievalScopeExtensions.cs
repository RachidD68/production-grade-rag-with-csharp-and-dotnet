using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using SmartDocs.Core.Authorization;

namespace SmartDocs.Mcp;

/// <summary>
/// Begins one <see cref="RetrievalContext"/> scope per MCP tool call and per resource read.
/// </summary>
/// <remarks>
/// <para>
/// The filter resolves the host's <see cref="IRetrievalScopeFactory"/> from the request's
/// services and calls <see cref="IRetrievalScopeFactory.BeginAsync"/> with the principal the
/// transport authenticated (<c>MessageContext.User</c>: the bearer-token principal over
/// Streamable HTTP, <see langword="null"/> on stdio) and the MCP request id. The scope is
/// ambient (<see cref="AmbientRetrievalContextAccessor"/>), so the tool body and everything
/// it awaits read the same context, and it ends when the call returns.
/// </para>
/// <para>
/// HTTP hosts register <c>ClaimsRetrievalScopeFactory</c> (tenant and subject from the
/// token, entitlements from the composition's source, the active generation pinned once);
/// the stdio host registers <see cref="DemoRetrievalScopeFactory"/>, a fixed demo subject
/// whose entitlements and generation are re-read on every call.
/// </para>
/// <para>
/// Access is denied by default. A host without a scope factory, an anonymous principal or a
/// principal without a tenant gets an error result (tools) or an <see cref="McpException"/>
/// (resources), and the tool never runs. The tools also refuse a call that reaches them with
/// no context, so a host that forgets this filter fails closed.
/// </para>
/// <para>
/// Only <see cref="RetrievalContextRequiredException"/> is mapped to that access-denied
/// result. Any other failure of the scope factory (an entitlement source that throws, no
/// active generation, a cancelled call) is not caught: it propagates out of the filter, so
/// the SDK turns it into an error response and the tool never runs. That is still fail-closed,
/// but the client sees the SDK's error, not <see cref="AccessDeniedMessage"/>.
/// </para>
/// </remarks>
public static class McpRetrievalScopeExtensions
{
    /// <summary>The text of the error result returned when no context can be built for a call.</summary>
    public const string AccessDeniedMessage = "Access denied: this call has no authenticated retrieval context.";

    /// <summary>Begin a retrieval scope around every tool call and resource read of this server.</summary>
    /// <param name="builder">The MCP server builder.</param>
    /// <returns>The same builder.</returns>
    public static IMcpServerBuilder WithSmartDocsRetrievalScope(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithRequestFilters(filters =>
        {
            filters.AddCallToolFilter(next => async (request, cancellationToken) =>
            {
                RetrievalScope scope;
                try
                {
                    scope = await BeginAsync(request.Services, request.User, RequestIdOf(request.JsonRpcRequest), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (RetrievalContextRequiredException)
                {
                    return new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = AccessDeniedMessage }],
                    };
                }
                using (scope)
                {
                    return await next(request, cancellationToken).ConfigureAwait(false);
                }
            });
            filters.AddReadResourceFilter(next => async (request, cancellationToken) =>
            {
                RetrievalScope scope;
                try
                {
                    scope = await BeginAsync(request.Services, request.User, RequestIdOf(request.JsonRpcRequest), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (RetrievalContextRequiredException)
                {
                    throw new McpException(AccessDeniedMessage);
                }
                using (scope)
                {
                    return await next(request, cancellationToken).ConfigureAwait(false);
                }
            });
        });
    }

    private static ValueTask<RetrievalScope> BeginAsync(
        IServiceProvider? services, ClaimsPrincipal? user, string requestId, CancellationToken cancellationToken)
    {
        var factory = services?.GetService<IRetrievalScopeFactory>()
            ?? throw new RetrievalContextRequiredException(DisclosureBoundary.McpTool);
        return factory.BeginAsync(user, requestId, cancellationToken);
    }

    // The MCP request id, made unique per call: stateless clients reuse small integer ids.
    private static string RequestIdOf(JsonRpcRequest request) =>
        string.Create(CultureInfo.InvariantCulture, $"mcp:{request.Id}:{Guid.NewGuid():N}");
}
