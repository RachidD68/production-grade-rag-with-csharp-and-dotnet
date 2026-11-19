using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SmartDocs.Core.Documents;

namespace SmartDocs.Evaluation.Runs;

/// <summary>
/// The JSON form of an <see cref="EvalRunRecord"/>: the shape of the committed
/// <c>eval-baseline.json</c> (reference). camelCase, enums as names, null
/// members omitted, LF line endings. A file whose schema version is not
/// <see cref="EvalRunRecord.CurrentSchemaVersion"/> is refused before it is read.
/// </summary>
public static class EvalRunJson
{
    /// <summary>The indented JSON of <paramref name="run"/>, ending without a newline.</summary>
    public static string Serialize(EvalRunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return JsonSerializer.Serialize(run, EvalRunSerialization.TypeInfo<EvalRunRecord>(EvalRunSerialization.Indented))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>Read a run written by <see cref="Serialize"/>.</summary>
    /// <exception cref="InvalidDataException">
    /// The text is not JSON, has no schema version, has another schema version, or lacks the identity block.
    /// </exception>
    public static EvalRunRecord Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        EvalRunSerialization.RequireCurrentSchema(json, "baseline");
        EvalRunRecord? run;
        try
        {
            run = JsonSerializer.Deserialize(json, EvalRunSerialization.TypeInfo<EvalRunRecord>(EvalRunSerialization.Compact));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"the run is not a valid schema {EvalRunRecord.CurrentSchemaVersion} record: {ex.Message}", ex);
        }
        return EvalRunSerialization.Validate(run, "baseline");
    }
}

/// <summary>Line 1 of a JSONL run record.</summary>
internal sealed record EvalRunHeader(int SchemaVersion, EvalRunIdentity? Identity);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    NewLine = "\n")]
[JsonSerializable(typeof(EvalRunRecord))]
[JsonSerializable(typeof(EvalRunHeader))]
[JsonSerializable(typeof(EvalCaseRecord))]
internal sealed partial class EvalRunJsonContext : JsonSerializerContext;

/// <summary>Shared options and checks for the JSON and JSONL forms.</summary>
internal static class EvalRunSerialization
{
    /// <summary>One JSON value per line: the JSONL form.</summary>
    public static readonly JsonSerializerOptions Compact = Create(indented: false);

    /// <summary>The baseline file form.</summary>
    public static readonly JsonSerializerOptions Indented = Create(indented: true);

    public static JsonTypeInfo<T> TypeInfo<T>(JsonSerializerOptions options) => (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));

    /// <summary>Refuse a document whose top-level schema version is missing or not current.</summary>
    public static void RequireCurrentSchema(string json, string what)
    {
        int? version = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(property.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase)
                        && property.Value.TryGetInt32(out var v))
                    {
                        version = v;
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"the {what} is not valid JSON: {ex.Message}", ex);
        }
        if (version is null)
        {
            throw new InvalidDataException(
                $"the {what} has no schema version; this runner reads schema {EvalRunRecord.CurrentSchemaVersion} only.");
        }
        if (version != EvalRunRecord.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"the {what} schema version {version} is not {EvalRunRecord.CurrentSchemaVersion}.");
        }
    }

    /// <summary>Refuse a record whose identity or case list did not come through.</summary>
    public static EvalRunRecord Validate(EvalRunRecord? run, string what)
    {
        if (run is null)
        {
            throw new InvalidDataException($"the {what} is empty.");
        }
        if (run.Identity is null)
        {
            throw new InvalidDataException($"the {what} has no identity block.");
        }
        if (run.Cases is null || run.Cases.Any(c => c is null))
        {
            throw new InvalidDataException($"the {what} has a missing case list or an empty case.");
        }
        return run;
    }

    private static JsonSerializerOptions Create(bool indented)
    {
        var options = new JsonSerializerOptions(EvalRunJsonContext.Default.Options)
        {
            WriteIndented = indented,
            TypeInfoResolver = EvalRunJsonContext.Default.WithAddedModifier(static info =>
            {
                // EvidenceIdentity.StorageKey is computed from three other members; writing
                // it would only add a value the reader ignores.
                if (info.Type == typeof(EvidenceIdentity))
                {
                    for (int i = info.Properties.Count - 1; i >= 0; i--)
                    {
                        if (info.Properties[i].Name == "storageKey")
                        {
                            info.Properties.RemoveAt(i);
                        }
                    }
                }
            }),
        };
        options.MakeReadOnly();
        return options;
    }
}
