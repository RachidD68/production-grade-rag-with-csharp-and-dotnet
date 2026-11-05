using Microsoft.Extensions.AI;
using SmartDocs.Core.Documents;

namespace SmartDocs.Generation.Citations;

/// <summary>
/// The verification step that is allowed to decide whether a cited source
/// supports a claim. <see cref="CitationPipeline.VerifyAsync"/> applies only
/// <see cref="CitationStatus.Supported"/> and <see cref="CitationStatus.Unsupported"/>
/// verdicts; any other return value leaves the citation
/// <see cref="CitationStatus.Unverified"/>.
/// </summary>
public interface ICitationVerifier
{
    /// <summary>Judge whether <paramref name="source"/> supports <paramref name="claimText"/>.</summary>
    ValueTask<CitationStatus> VerifyAsync(string claimText, RetrievalResult source, CancellationToken cancellationToken = default);
}

/// <summary>
/// LLM-as-judge <see cref="ICitationVerifier"/>: asks an <see cref="IChatClient"/>
/// (ideally a different deployment from the one that wrote the answer) whether
/// the source text supports the claim, and reads a one-word verdict. A reply
/// that is neither <c>SUPPORTED</c> nor <c>UNSUPPORTED</c> is treated as no
/// verdict (<see cref="CitationStatus.Unverified"/>), never as support. The
/// judge is a model too: its verdict is evidence, not proof.
/// </summary>
public sealed class ChatClientCitationVerifier : ICitationVerifier
{
    private readonly IChatClient _judge;
    private readonly ChatOptions? _options;

    /// <param name="judge">The chat client used as the judge.</param>
    /// <param name="options">Optional request options (e.g. a judge model id, <c>Temperature = 0</c>).</param>
    public ChatClientCitationVerifier(IChatClient judge, ChatOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(judge);
        _judge = judge;
        _options = options;
    }

    /// <inheritdoc />
    public async ValueTask<CitationStatus> VerifyAsync(
        string claimText,
        RetrievalResult source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claimText);
        ArgumentNullException.ThrowIfNull(source);
        if (string.IsNullOrWhiteSpace(claimText))
        {
            return CitationStatus.Unverified;
        }

        var prompt = $"""
            You are checking a citation. Decide whether the SOURCE, on its own,
            states or directly implies the CLAIM. Reply with exactly one word:
            SUPPORTED or UNSUPPORTED.

            SOURCE:
            {source.Chunk.Text}

            CLAIM:
            {claimText}
            """;

        var response = await _judge.GetResponseAsync(prompt, _options, cancellationToken).ConfigureAwait(false);
        var verdict = (response.Text ?? string.Empty).Trim().TrimEnd('.').ToUpperInvariant();
        return verdict switch
        {
            "SUPPORTED" => CitationStatus.Supported,
            "UNSUPPORTED" => CitationStatus.Unsupported,
            _ => CitationStatus.Unverified,
        };
    }
}
