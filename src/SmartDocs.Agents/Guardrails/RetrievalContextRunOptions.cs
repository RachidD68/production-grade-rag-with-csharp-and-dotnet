using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Authorization;

namespace SmartDocs.Agents.Guardrails;

/// <summary>
/// Carries the caller's <see cref="RetrievalContext"/> on <see cref="AgentRunOptions"/>,
/// so a host that runs an agent outside an ambient retrieval scope can still hand the
/// authorized context to the run. Trusted host code sets it; the model never sees it.
/// </summary>
public static class RetrievalContextRunOptions
{
    /// <summary>The <see cref="AgentRunOptions.AdditionalProperties"/> key.</summary>
    public const string Key = "smartdocs.retrieval-context";

    /// <summary>
    /// A copy of <paramref name="options"/> (or new options) that carries
    /// <paramref name="context"/>. The input is never modified.
    /// </summary>
    public static AgentRunOptions With(this AgentRunOptions? options, RetrievalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var copy = options?.Clone() ?? new AgentRunOptions();
        var properties = copy.AdditionalProperties is null
            ? []
            : new AdditionalPropertiesDictionary(copy.AdditionalProperties);
        properties[Key] = context;
        copy.AdditionalProperties = properties;
        return copy;
    }

    /// <summary>The context carried by <paramref name="options"/>, or <see langword="null"/>.</summary>
    public static RetrievalContext? TryGet(AgentRunOptions? options) =>
        options?.AdditionalProperties is { } properties &&
        properties.TryGetValue(Key, out var value) &&
        value is RetrievalContext context
            ? context
            : null;
}

/// <summary>Resolves the context an agent tool runs under.</summary>
internal static class AgentRetrievalContext
{
    /// <summary>
    /// The ambient context when one is active, else the one on the current run's
    /// options (<see cref="AIAgent.CurrentRunContext"/>), else <see langword="null"/>.
    /// </summary>
    public static RetrievalContext? Current() =>
        new AmbientRetrievalContextAccessor().Current
        ?? RetrievalContextRunOptions.TryGet(AIAgent.CurrentRunContext?.RunOptions);

    /// <summary>
    /// Begins the ambient scope for <see cref="Current"/> (a no-op scope when it is already
    /// ambient), or returns <see langword="null"/> when there is no context.
    /// </summary>
    public static RetrievalScope? BeginCurrent() =>
        Current() is { } context ? AmbientRetrievalContextAccessor.Begin(context) : null;
}
