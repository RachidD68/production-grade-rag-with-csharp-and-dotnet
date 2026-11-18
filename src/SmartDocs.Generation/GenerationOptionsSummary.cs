using System.Globalization;
using Microsoft.Extensions.AI;

namespace SmartDocs.Generation;

/// <summary>
/// A short, stable, culture-invariant description of the generation
/// parameters a request was sent with, for the audit log and replay. Only the
/// sampling parameters that change the output are listed, in a fixed order:
/// <c>modelId</c>, <c>temperature</c>, <c>topP</c>, <c>topK</c>,
/// <c>maxOutputTokens</c>, <c>frequencyPenalty</c>, <c>presencePenalty</c>,
/// <c>seed</c>, then <c>instructionsSha256</c> (the SHA-256 of
/// <see cref="ChatOptions.Instructions"/>, which the model receives in addition
/// to the hashed user prompt), separated by <c>;</c>. Tools, response format and
/// provider-specific additional properties are not summarized. When none is set
/// the request ran on the provider's defaults, reported as
/// <see cref="ProviderDefaults"/>.
/// </summary>
public static class GenerationOptionsSummary
{
    /// <summary>The summary of a request that set no generation parameters.</summary>
    public const string ProviderDefaults = "provider-defaults";

    /// <summary>Describe <paramref name="options"/>; see the type remarks for the format.</summary>
    public static string Describe(ChatOptions? options)
    {
        if (options is null)
        {
            return ProviderDefaults;
        }

        var parts = new List<string>(9);
        Add(parts, "modelId", options.ModelId);
        Add(parts, "temperature", options.Temperature);
        Add(parts, "topP", options.TopP);
        Add(parts, "topK", options.TopK);
        Add(parts, "maxOutputTokens", options.MaxOutputTokens);
        Add(parts, "frequencyPenalty", options.FrequencyPenalty);
        Add(parts, "presencePenalty", options.PresencePenalty);
        Add(parts, "seed", options.Seed);
        if (!string.IsNullOrEmpty(options.Instructions))
        {
            parts.Add("instructionsSha256=" + Citations.CitationEvidence.Sha256(options.Instructions));
        }
        return parts.Count == 0 ? ProviderDefaults : string.Join(';', parts);
    }

    private static void Add(List<string> parts, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            parts.Add(name + "=" + value);
        }
    }

    private static void Add<T>(List<string> parts, string name, T? value)
        where T : struct, IFormattable
    {
        if (value is { } v)
        {
            parts.Add(name + "=" + v.ToString(null, CultureInfo.InvariantCulture));
        }
    }
}
