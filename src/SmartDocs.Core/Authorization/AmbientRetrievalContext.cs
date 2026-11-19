using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using SmartDocs.Core.Generations;

namespace SmartDocs.Core.Authorization;

/// <summary>Reads the <see cref="RetrievalContext"/> of the current request.</summary>
public interface IRetrievalContextAccessor
{
    /// <summary>The current request's context, or <see langword="null"/> outside a request scope (deny).</summary>
    RetrievalContext? Current { get; }
}

/// <summary>
/// Singleton-safe accessor over an <see cref="AsyncLocal{T}"/>: the value flows into
/// every await of the request, including agent tool calls and MCP tool bodies, without
/// capturing a scoped service.
/// </summary>
/// <remarks>
/// <para>
/// The async-local holds a small mutable holder, as <c>IHttpContextAccessor</c> does.
/// <see cref="RetrievalScope.Dispose"/> clears the holder, so a flow that outlives its
/// request (a fire-and-forget task) sees no context and is denied by default.
/// </para>
/// <para>
/// An <c>async</c> method cannot set an async-local for its caller, because the
/// caller's execution context is restored when the method returns. The resolving
/// overload <see cref="BeginAsync(string, Func{CancellationToken, ValueTask{RetrievalContext}}, CancellationToken)"/>
/// therefore installs the holder synchronously, in the caller's context, and fills
/// it once the context is resolved. Scope factories use it.
/// </para>
/// </remarks>
public sealed class AmbientRetrievalContextAccessor : IRetrievalContextAccessor
{
    private static readonly AsyncLocal<Holder?> Ambient = new();

    /// <inheritdoc />
    public RetrievalContext? Current => Resolve(Ambient.Value);

    /// <summary>
    /// Begin a scope for <paramref name="context"/>. Beginning a scope with a different
    /// <see cref="RetrievalContext.RequestId"/> while one is active throws (one request,
    /// one context); re-beginning the SAME context is a no-op scope. Disposing the scope
    /// restores the outer value.
    /// </summary>
    public static RetrievalScope Begin(RetrievalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = Ambient.Value;
        var outer = Resolve(previous);
        if (outer is not null)
        {
            EnsureSameRequest(outer, context.RequestId);
            if (outer == context)
            {
                return new RetrievalScope(context, holder: null, previous: null);
            }
        }

        var holder = new Holder { Context = context };
        Ambient.Value = holder;
        return new RetrievalScope(context, holder, previous);
    }

    /// <summary>
    /// Begin a scope whose context is resolved asynchronously (entitlements, active
    /// generation). The ambient holder is installed before the first await, in the
    /// caller's execution context, so the caller sees the context after awaiting the
    /// result. While resolving, and if resolving fails, the outer value stays visible.
    /// </summary>
    /// <param name="requestId">The request the context will be for; checked against an active scope up front.</param>
    /// <param name="resolveContext">Builds the context.</param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    public static ValueTask<RetrievalScope> BeginAsync(
        string requestId,
        Func<CancellationToken, ValueTask<RetrievalContext>> resolveContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(requestId);
        ArgumentNullException.ThrowIfNull(resolveContext);
        var previous = Ambient.Value;
        if (Resolve(previous) is { } outer)
        {
            EnsureSameRequest(outer, requestId);
        }

        // Deliberately not an async method: this assignment must land in the caller's context.
        var holder = new Holder { Fallback = previous };
        Ambient.Value = holder;
        return CompleteAsync(holder, previous, requestId, resolveContext, cancellationToken);
    }

    private static async ValueTask<RetrievalScope> CompleteAsync(
        Holder holder,
        Holder? previous,
        string requestId,
        Func<CancellationToken, ValueTask<RetrievalContext>> resolveContext,
        CancellationToken cancellationToken)
    {
        var context = await resolveContext(cancellationToken).ConfigureAwait(false);
        if (!string.Equals(context.RequestId, requestId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The resolved context is for request '{context.RequestId}', not '{requestId}'.");
        }
        holder.Context = context;
        holder.Fallback = null;
        return new RetrievalScope(context, holder, previous);
    }

    internal static void End(Holder holder, Holder? previous)
    {
        holder.Context = null;
        holder.Fallback = null;
        Ambient.Value = previous;
    }

    private static void EnsureSameRequest(RetrievalContext outer, string requestId)
    {
        if (!string.Equals(outer.RequestId, requestId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"A RetrievalContext for request '{outer.RequestId}' is already active; one request has one context (got '{requestId}').");
        }
    }

    private static RetrievalContext? Resolve(Holder? holder)
    {
        while (holder is not null)
        {
            if (holder.Context is { } context)
            {
                return context;
            }
            holder = holder.Fallback;
        }
        return null;
    }

    internal sealed class Holder
    {
        public RetrievalContext? Context { get; set; }

        public Holder? Fallback { get; set; }
    }
}

/// <summary>An active ambient retrieval scope; dispose it at the end of the request.</summary>
public sealed class RetrievalScope : IDisposable, IAsyncDisposable
{
    private readonly AmbientRetrievalContextAccessor.Holder? _holder;
    private readonly AmbientRetrievalContextAccessor.Holder? _previous;
    private bool _disposed;

    internal RetrievalScope(RetrievalContext context, AmbientRetrievalContextAccessor.Holder? holder, AmbientRetrievalContextAccessor.Holder? previous)
    {
        Context = context;
        _holder = holder;
        _previous = previous;
    }

    /// <summary>The context of the scope.</summary>
    public RetrievalContext Context { get; }

    /// <summary>End the scope and restore the outer value. A no-op scope does nothing.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_holder is not null)
        {
            AmbientRetrievalContextAccessor.End(_holder, _previous);
        }
    }

    /// <summary>Same as <see cref="Dispose"/>; lets hosts write <c>await using</c>.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Builds the request's <see cref="RetrievalContext"/> and begins its ambient scope.</summary>
/// <remarks>
/// <para>
/// An implementation must install the async-local holder synchronously, in the caller's
/// execution context: <see cref="BeginAsync"/> must NOT be an <c>async</c> method, or the
/// ambient scope is lost when it returns. Delegate to
/// <see cref="AmbientRetrievalContextAccessor.BeginAsync(string, Func{CancellationToken, ValueTask{RetrievalContext}}, CancellationToken)"/>,
/// which does this and resolves the context asynchronously.
/// </para>
/// <para>
/// When resolution fails (unknown subject, unset pointer), an empty holder is left in
/// the caller's flow. It resolves to the outer value (none at a request edge), so the
/// caller still sees no context and is denied by default.
/// </para>
/// </remarks>
public interface IRetrievalScopeFactory
{
    /// <summary>
    /// Reads the subject's entitlements and the active generation ONCE, builds the
    /// context and begins the ambient scope. Throws
    /// <see cref="RetrievalContextRequiredException"/> when the principal is anonymous,
    /// has no tenant, or is unknown or disabled.
    /// </summary>
    ValueTask<RetrievalScope> BeginAsync(ClaimsPrincipal? principal, string requestId, CancellationToken cancellationToken = default);
}

/// <summary>
/// For the stdio MCP host, the offline demo and tests: a fixed demo principal, but the
/// entitlements and the active generation are resolved on EVERY call, so a publish or a
/// revocation is seen by the next request (no permanent pin).
/// </summary>
/// <param name="entitlements">Where the demo subject's entitlements are read.</param>
/// <param name="pointer">The active-generation pointer.</param>
/// <param name="tenantId">The demo tenant.</param>
/// <param name="subjectId">The demo subject.</param>
[SuppressMessage("Naming", "CA1720:Identifiers should not contain type names",
    Justification = "\"pointer\" is the active-generation pointer of the generation design, not a raw pointer.")]
public sealed class DemoRetrievalScopeFactory(
    IEntitlementSource entitlements,
    IActiveGenerationPointer pointer,
    string tenantId = "contoso-demo",
    string subjectId = "demo-user") : IRetrievalScopeFactory
{
    private readonly IEntitlementSource _entitlements = entitlements ?? throw new ArgumentNullException(nameof(entitlements));
    private readonly IActiveGenerationPointer _pointer = pointer ?? throw new ArgumentNullException(nameof(pointer));

    /// <inheritdoc />
    /// <remarks>The principal is ignored: the demo subject is fixed.</remarks>
    public ValueTask<RetrievalScope> BeginAsync(ClaimsPrincipal? principal, string requestId, CancellationToken cancellationToken = default) =>
        AmbientRetrievalContextAccessor.BeginAsync(requestId, ct => ResolveAsync(requestId, ct), cancellationToken);

    private async ValueTask<RetrievalContext> ResolveAsync(string requestId, CancellationToken cancellationToken)
    {
        var current = await _entitlements.GetAsync(tenantId, subjectId, cancellationToken).ConfigureAwait(false);
        if (current is null || current.Disabled)
        {
            throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
        }
        var active = await _pointer.ReadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The active-generation pointer ({_pointer.Kind}) is unset; publish a generation first.");

        return new RetrievalContext
        {
            TenantId = tenantId,
            SubjectId = subjectId,
            Security = current.Security,
            Groups = current.Groups,
            AclPolicyVersion = current.PolicyVersion,
            IndexGeneration = active.GenerationId,
            PhysicalIndexName = active.PhysicalIndexName,
            RequestId = requestId,
        };
    }
}

/// <summary>
/// Thrown where retrieval needs a <see cref="RetrievalContext"/> and none is present.
/// Access is denied by default: there is no anonymous fallback scope.
/// </summary>
/// <param name="boundary">The boundary that found no context.</param>
public sealed class RetrievalContextRequiredException(DisclosureBoundary boundary)
    : InvalidOperationException($"No RetrievalContext at boundary {boundary}; access is denied by default.")
{
    /// <summary>The boundary that found no context.</summary>
    public DisclosureBoundary Boundary { get; } = boundary;
}
