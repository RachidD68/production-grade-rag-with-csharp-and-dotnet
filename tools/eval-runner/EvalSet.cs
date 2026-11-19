using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartDocs.Core.Documents;
using SmartDocs.Evaluation;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>One line of an eval-set <c>.jsonl</c> file.</summary>
/// <param name="Id">Stable case id (unique in the file).</param>
/// <param name="Question">The user question.</param>
/// <param name="RelevantDocumentIds">Corpus document ids that answer it; empty for an unanswerable case.</param>
/// <param name="ReferenceAnswer">The hand-written expected answer.</param>
/// <param name="Tags">Labels; an empty <paramref name="RelevantDocumentIds"/> requires the <c>unanswerable</c> tag.</param>
internal sealed record EvalSetLine(
    string Id,
    string Question,
    IReadOnlyList<string> RelevantDocumentIds,
    string ReferenceAnswer,
    IReadOnlyList<string> Tags);

/// <summary>
/// The manifest that pins an eval set: how many cases it holds, the SHA-256 of
/// the <c>.jsonl</c> (line endings normalized to LF), the fingerprint of the
/// corpus it was written for, and K.
/// </summary>
internal sealed record EvalSetManifest(
    string Name,
    int CaseCount,
    string JsonlSha256,
    string CorpusFingerprint,
    int K,
    string Created);

/// <summary>A loaded, validated eval set.</summary>
internal sealed record EvalSet(string Name, string JsonlPath, EvalSetManifest Manifest, IReadOnlyList<EvalCase> Cases);

/// <summary>Raised when an eval set or its manifest is missing, malformed or does not match.</summary>
internal sealed class EvalSetException(string message) : Exception(message);

/// <summary>
/// Loads <c>data/eval-sets/&lt;name&gt;.jsonl</c> with its
/// <c>&lt;name&gt;.manifest.json</c> and refuses any mismatch: case count,
/// file hash, corpus fingerprint, K, duplicate ids, unknown document ids, or an
/// unanswerable case without its tag.
/// </summary>
internal static class EvalSetLoader
{
    public const string DefaultName = "smartdocs-hr";

    /// <summary>The default set, copied next to the runner from <c>data/eval-sets/</c> at build time.</summary>
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "eval-sets", DefaultName + ".jsonl");

    /// <summary>The manifest that belongs to <paramref name="jsonlPath"/> (<c>x.jsonl</c> → <c>x.manifest.json</c>).</summary>
    public static string ManifestPathFor(string jsonlPath)
    {
        ArgumentNullException.ThrowIfNull(jsonlPath);
        var dir = Path.GetDirectoryName(Path.GetFullPath(jsonlPath)) ?? ".";
        return Path.Combine(dir, Path.GetFileNameWithoutExtension(jsonlPath) + ".manifest.json");
    }

    /// <summary>Load and validate the default set against the eval corpus.</summary>
    public static EvalSet LoadDefault() => Load(DefaultPath, EvalCorpus.BuildChunks());

    /// <summary>Load the set and check it against its manifest and the corpus.</summary>
    public static EvalSet Load(string jsonlPath, IReadOnlyList<DocumentChunk> corpus)
    {
        ArgumentNullException.ThrowIfNull(jsonlPath);
        ArgumentNullException.ThrowIfNull(corpus);
        var (cases, hash) = ReadCases(jsonlPath, corpus);

        var manifestPath = ManifestPathFor(jsonlPath);
        if (!File.Exists(manifestPath))
        {
            throw new EvalSetException($"no manifest at {manifestPath}; write one with --write-manifest after reviewing the set.");
        }
        EvalSetManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), EvalSetJsonContext.Default.EvalSetManifest);
        }
        catch (JsonException ex)
        {
            throw new EvalSetException($"manifest {manifestPath} is not valid: {ex.Message}");
        }
        if (manifest is null)
        {
            throw new EvalSetException($"manifest {manifestPath} is empty.");
        }

        var name = Path.GetFileNameWithoutExtension(jsonlPath);
        var problems = new List<string>();
        if (!string.Equals(manifest.Name, name, StringComparison.Ordinal))
        {
            problems.Add($"name '{manifest.Name}' is not '{name}'");
        }
        if (manifest.CaseCount != cases.Count)
        {
            problems.Add($"case count {manifest.CaseCount} but the file holds {cases.Count}");
        }
        if (!string.Equals(manifest.JsonlSha256, hash, StringComparison.Ordinal))
        {
            problems.Add($"jsonl hash {manifest.JsonlSha256} but the file hashes to {hash}");
        }
        var corpusFingerprint = EvalCorpus.CorpusFingerprint(corpus);
        if (!string.Equals(manifest.CorpusFingerprint, corpusFingerprint, StringComparison.Ordinal))
        {
            problems.Add("the corpus fingerprint differs: the set was written for another corpus");
        }
        if (manifest.K != EvalCorpus.K)
        {
            problems.Add($"K={manifest.K} but the runner uses K={EvalCorpus.K}");
        }
        if (problems.Count > 0)
        {
            throw new EvalSetException(
                $"eval set {jsonlPath} does not match its manifest: {string.Join("; ", problems)}. " +
                "Review the change, then re-pin it with --write-manifest.");
        }
        return new EvalSet(name, jsonlPath, manifest, cases);
    }

    /// <summary>
    /// Write (or rewrite) the manifest for <paramref name="jsonlPath"/> from its
    /// current content. An existing manifest's creation date is kept.
    /// </summary>
    public static EvalSetManifest WriteManifest(string jsonlPath, IReadOnlyList<DocumentChunk> corpus, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(jsonlPath);
        ArgumentNullException.ThrowIfNull(corpus);
        var (cases, hash) = ReadCases(jsonlPath, corpus);
        var manifestPath = ManifestPathFor(jsonlPath);
        var created = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (File.Exists(manifestPath))
        {
            try
            {
                created = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), EvalSetJsonContext.Default.EvalSetManifest)
                    ?.Created ?? created;
            }
            catch (JsonException)
            {
                // A broken manifest is replaced; keep today's date.
            }
        }
        var manifest = new EvalSetManifest(
            Path.GetFileNameWithoutExtension(jsonlPath), cases.Count, hash, EvalCorpus.CorpusFingerprint(corpus),
            EvalCorpus.K, created);
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, EvalSetJsonContext.Default.EvalSetManifest) + "\n");
        return manifest;
    }

    /// <summary>SHA-256 of the file with CRLF normalized to LF, so a Windows checkout hashes like Linux.</summary>
    public static string HashJsonl(string jsonlPath)
    {
        ArgumentNullException.ThrowIfNull(jsonlPath);
        var text = File.ReadAllText(jsonlPath, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static (List<EvalCase> Cases, string Hash) ReadCases(string jsonlPath, IReadOnlyList<DocumentChunk> corpus)
    {
        if (!File.Exists(jsonlPath))
        {
            throw new EvalSetException($"no eval set at {jsonlPath}.");
        }
        var documentIds = corpus.Select(c => c.DocumentId).ToHashSet(StringComparer.Ordinal);
        var cases = new List<EvalCase>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int lineNumber = 0;
        foreach (var raw in File.ReadLines(jsonlPath, Encoding.UTF8))
        {
            lineNumber++;
            if (raw.Trim().Length == 0)
            {
                continue;
            }
            EvalSetLine? line;
            try
            {
                line = JsonSerializer.Deserialize(raw, EvalSetJsonContext.Default.EvalSetLine);
            }
            catch (JsonException ex)
            {
                throw new EvalSetException($"{jsonlPath}:{lineNumber}: not a valid case: {ex.Message}");
            }
            var where = $"{jsonlPath}:{lineNumber}";
            if (line is null || string.IsNullOrWhiteSpace(line.Id) || string.IsNullOrWhiteSpace(line.Question)
                || string.IsNullOrWhiteSpace(line.ReferenceAnswer) || line.RelevantDocumentIds is null || line.Tags is null)
            {
                throw new EvalSetException($"{where}: id, question, relevantDocumentIds, referenceAnswer and tags are all required.");
            }
            if (!seen.Add(line.Id))
            {
                throw new EvalSetException($"{where}: case id '{line.Id}' appears more than once.");
            }
            var unknown = line.RelevantDocumentIds.Where(d => !documentIds.Contains(d)).ToList();
            if (unknown.Count > 0)
            {
                throw new EvalSetException($"{where}: case '{line.Id}' names documents not in the corpus: {string.Join(", ", unknown)}.");
            }
            bool tagged = line.Tags.Contains(EvalCase.UnanswerableTag, StringComparer.Ordinal);
            if (tagged != (line.RelevantDocumentIds.Count == 0))
            {
                throw new EvalSetException(
                    $"{where}: case '{line.Id}': an empty relevantDocumentIds list and the '{EvalCase.UnanswerableTag}' tag go together.");
            }
            cases.Add(new EvalCase(
                line.Id,
                new GoldenItem(
                    Query: line.Question,
                    ExpectedDocumentIds: new HashSet<string>(line.RelevantDocumentIds, StringComparer.Ordinal),
                    ReferenceAnswer: line.ReferenceAnswer),
                line.ReferenceAnswer,
                line.Tags));
        }
        if (cases.Count == 0)
        {
            throw new EvalSetException($"{jsonlPath} holds no cases.");
        }
        return (cases, HashJsonl(jsonlPath));
    }
}

/// <summary>Source-generated JSON for the eval-set files: camelCase, unknown properties refused.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    WriteIndented = true,
    NewLine = "\n")]
[JsonSerializable(typeof(EvalSetLine))]
[JsonSerializable(typeof(EvalSetManifest))]
internal sealed partial class EvalSetJsonContext : JsonSerializerContext;
