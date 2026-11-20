using System.Text.Json;

namespace RagInDotNet.Samples.ContextualRetrievalDemo;

/// <summary>What the configured-mode probe found: <see cref="Refusal"/> is null when the run can start.</summary>
/// <param name="Refusal">Why configured mode cannot run, or <see langword="null"/>.</param>
internal sealed record OllamaProbeResult(string? Refusal)
{
    /// <summary>0 when the model is there, 2 (refused) otherwise.</summary>
    public int ExitCode => Refusal is null ? 0 : 2;
}

/// <summary>
/// Checks, before the ladder starts, that the Ollama server answers and has the chat
/// model installed (<c>GET /api/tags</c>). A model name without a tag means
/// <c>:latest</c>, as in <c>ollama run</c>.
/// </summary>
internal static class OllamaProbe
{
    public static async Task<OllamaProbeResult> CheckAsync(
        HttpClient http, Uri endpoint, string model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);

        string body;
        try
        {
            using var response = await http.GetAsync(new Uri(endpoint, "/api/tags"), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new($"Ollama at {endpoint} answered {(int)response.StatusCode} to /api/tags; it cannot list its models.");
            }
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new($"--contextualizer configured needs a chat model, and Ollama is not reachable at {endpoint}.");
        }

        var installed = InstalledModels(body);
        if (installed is null)
        {
            return new($"Ollama at {endpoint} returned no model list from /api/tags.");
        }

        var wanted = model.Contains(':', StringComparison.Ordinal) ? model : model + ":latest";
        return installed.Contains(wanted, StringComparer.Ordinal)
            ? new OllamaProbeResult(Refusal: null)
            : new($"OLLAMA_CHAT_MODEL '{model}' is not installed on {endpoint} (installed: "
                + (installed.Count == 0 ? "none" : string.Join(", ", installed)) + $"). Run 'ollama pull {model}' first.");
    }

    private static List<string>? InstalledModels(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("models", out var models)
                || models.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            var names = new List<string>();
            foreach (var entry in models.EnumerateArray())
            {
                foreach (var field in (string[])["name", "model"])
                {
                    if (entry.ValueKind == JsonValueKind.Object
                        && entry.TryGetProperty(field, out var value)
                        && value.ValueKind == JsonValueKind.String
                        && value.GetString() is { Length: > 0 } name
                        && !names.Contains(name, StringComparer.Ordinal))
                    {
                        names.Add(name);
                    }
                }
            }
            return names;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
