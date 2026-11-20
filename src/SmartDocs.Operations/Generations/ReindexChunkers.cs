using System.Globalization;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Chunking;

namespace SmartDocs.Operations.Generations;

/// <summary>
/// Reference: the chunker ids a generation spec may name (<see cref="IndexGenerationSpec.ChunkerId"/>)
/// and the chunker each one builds. A rebuild with another chunker is another generation,
/// so the id must name the chunker exactly, settings included.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><description><c>recursive-{n}</c>: <see cref="RecursiveCharacterChunker"/> with a budget of <c>n</c> characters (<c>recursive-800</c> is the default spec).</description></item>
///   <item><description><c>sentence-{n}</c>: <see cref="SentenceChunker"/> with <c>n</c> sentences per chunk.</description></item>
/// </list>
/// </remarks>
public static class ReindexChunkers
{
    /// <summary>The ids this class resolves, for error messages and the usage text.</summary>
    public const string KnownIds = "recursive-<max-characters> (for example recursive-800), sentence-<sentences> (for example sentence-3)";

    /// <summary>The chunker a spec's chunker id names.</summary>
    /// <exception cref="InvalidOperationException">The id is not one of <see cref="KnownIds"/>.</exception>
    public static IChunker Resolve(string chunkerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chunkerId);
        var dash = chunkerId.LastIndexOf('-');
        if (dash > 0
            && int.TryParse(chunkerId.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            && size > 0
            && string.Equals(chunkerId, IdOf(chunkerId[..dash], size), StringComparison.Ordinal))
        {
            switch (chunkerId[..dash])
            {
                case "recursive":
                    return new RecursiveCharacterChunker(size);
                case "sentence":
                    return new SentenceChunker(size);
            }
        }
        throw new InvalidOperationException($"Unknown chunker id '{chunkerId}'. Known ids: {KnownIds}.");
    }

    /// <summary>The spec id of <paramref name="chunker"/>, or <see langword="null"/> when it has none (a custom chunker).</summary>
    public static string? IdOf(IChunker chunker)
    {
        ArgumentNullException.ThrowIfNull(chunker);
        return chunker switch
        {
            RecursiveCharacterChunker recursive => IdOf("recursive", recursive.MaxChunkSize),
            SentenceChunker sentence => IdOf("sentence", sentence.MaxSentencesPerChunk),
            _ => null,
        };
    }

    private static string IdOf(string kind, int size) => string.Create(CultureInfo.InvariantCulture, $"{kind}-{size}");
}
