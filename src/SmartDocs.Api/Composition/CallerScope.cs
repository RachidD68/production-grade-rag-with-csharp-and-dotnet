using System.Security.Claims;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Generation.Citations;
using SmartDocs.Routing.Filtering;

namespace SmartDocs.Api.Composition;

/// <summary>
/// Builds the caller's <see cref="SecurityContext"/> from the authenticated
/// <see cref="ClaimsPrincipal"/>: the <c>clearance</c>, <c>office</c> and <c>silo</c>
/// claims (the names the Ch 18 HTTP MCP host uses). Never from the request body.
/// </summary>
public static class ClaimsSecurityContext
{
    /// <summary>The claim that carries the caller's confidentiality ceiling.</summary>
    public const string ClearanceClaim = "clearance";

    /// <summary>The claim that restricts the caller to one office.</summary>
    public const string OfficeClaim = "office";

    /// <summary>The claim that restricts the caller to one silo.</summary>
    public const string SiloClaim = "silo";

    /// <summary>
    /// The security context of <paramref name="user"/>, or <see langword="null"/>
    /// when the request is not authenticated. An authenticated principal without a
    /// <c>clearance</c> claim gets the most restrictive level (<c>Public</c>).
    /// </summary>
    /// <param name="user">The request principal, or <see langword="null"/>.</param>
    public static SecurityContext? FromPrincipal(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var clearance = user.FindFirstValue(ClearanceClaim);
        var office = user.FindFirstValue(OfficeClaim);
        var silo = user.FindFirstValue(SiloClaim);
        return new SecurityContext(
            string.IsNullOrWhiteSpace(clearance) ? "Public" : clearance,
            Office: string.IsNullOrWhiteSpace(office) ? null : office,
            Silo: string.IsNullOrWhiteSpace(silo) ? null : silo);
    }
}

/// <summary>
/// Per-request view of a shared <see cref="IVectorStore"/> that ANDs the caller's
/// security filter into every search, as a true pre-filter (the store ranks only
/// the chunks the caller may see). With no security context (an anonymous request
/// in a host without authentication) searches are unfiltered, as before.
/// Writes pass through unchanged.
/// </summary>
internal sealed class CallerScopedVectorStore : IVectorStore
{
    private readonly IVectorStore _inner;
    private readonly MetadataFilter? _security;

    public CallerScopedVectorStore(IVectorStore inner, SecurityContext? security)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _security = security?.ToFilter();
    }

    public string CollectionName => _inner.CollectionName;

    public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) =>
        _inner.EnsureCollectionExistsAsync(cancellationToken);

    public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
        _inner.UpsertAsync(chunks, cancellationToken);

    public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector,
        int topK,
        MetadataFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        var effective = (_security, filter) switch
        {
            (null, _) => filter,
            (_, null) => _security,
            _ => _security.And(filter),
        };
        return _inner.SearchAsync(queryVector, topK, effective, cancellationToken);
    }

    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) =>
        _inner.DeleteAsync(chunkIds, cancellationToken);
}

/// <summary>
/// <see cref="IAuditCallerAccessor"/> over the current <see cref="HttpContext"/>:
/// the user id is the <see cref="ClaimTypes.NameIdentifier"/> claim (else the
/// identity name). Anonymous requests return <see langword="null"/>. Tenant and
/// data subject are left empty until the API carries them on the request.
/// </summary>
internal sealed class HttpContextAuditCallerAccessor : IAuditCallerAccessor
{
    private readonly IHttpContextAccessor _accessor;

    public HttpContextAuditCallerAccessor(IHttpContextAccessor accessor)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        _accessor = accessor;
    }

    public AuditCaller? GetCaller()
    {
        var user = _accessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        return new AuditCaller(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.Identity.Name);
    }
}
