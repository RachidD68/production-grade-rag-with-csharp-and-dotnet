using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Authorization;

namespace SmartDocs.Agents.Guardrails;

/// <summary>
/// Carries the caller's <see cref="RetrievalContext"/> on <see cref="AgentRunOptions"/>,
/// so a host that runs an agent outside an ambient retrieval scope can still hand the
/// authorized context to the run. Trusted host code sets it.
/// </summary>
/// <remarks>
/// <see cref="ChatClientAgent"/> copies the run's additional properties into the request's
/// <see cref="ChatOptions.AdditionalProperties"/>. The provider must never receive the
/// context, so every SmartDocs agent strips <see cref="Key"/> right above the provider
/// client (<see cref="UseRetrievalContextStripping"/>); a hand-built agent over a provider
/// client must add the same stage.
/// </remarks>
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

    /// <summary>
    /// Adds a chat-client stage that removes <see cref="Key"/> from
    /// <see cref="ChatOptions.AdditionalProperties"/> before the request reaches the inner
    /// client (the model provider). Put it innermost, directly over the provider client.
    /// </summary>
    /// <remarks>
    /// <see cref="ChatClientAgent"/> copies <see cref="AgentRunOptions.AdditionalProperties"/>
    /// into the request's <see cref="ChatOptions.AdditionalProperties"/>, and a provider client
    /// may serialize those into the request body. The tools never need the key there: they read
    /// the context from <see cref="AIAgent.CurrentRunContext"/>. The caller's options are never
    /// modified; a request that carries the key gets a clone without it. The
    /// <see cref="SmartDocsAgent"/> factories and <see cref="MultiAgentWorkflow"/> add this stage.
    /// </remarks>
    public static ChatClientBuilder UseRetrievalContextStripping(this ChatClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use((messages, options, next, cancellationToken) => next(messages, Strip(options), cancellationToken));
    }

    /// <summary><paramref name="client"/> with <see cref="UseRetrievalContextStripping"/> over it.</summary>
    public static IChatClient WithRetrievalContextStripped(this IChatClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.AsBuilder().UseRetrievalContextStripping().Build();
    }

    private static ChatOptions? Strip(ChatOptions? options)
    {
        if (options?.AdditionalProperties is not { } properties || !properties.ContainsKey(Key))
        {
            return options;
        }
        var copy = options.Clone();
        var kept = new AdditionalPropertiesDictionary(properties);
        kept.Remove(Key);
        copy.AdditionalProperties = kept.Count == 0 ? null : kept;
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
