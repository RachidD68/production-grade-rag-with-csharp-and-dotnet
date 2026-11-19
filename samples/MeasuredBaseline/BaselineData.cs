using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartDocs.Core.Documents;

namespace RagInDotNet.Samples.MeasuredBaseline;

/// <summary>One line of the gold set: a stable id, a question, the documents that answer it and a reference answer.</summary>
internal sealed record GoldCase(
    string Id,
    string Question,
    IReadOnlyList<string> RelevantDocumentIds,
    string ReferenceAnswer,
    IReadOnlyList<string> Tags)
{
    /// <summary>No document answers the question: abstaining is the right answer.</summary>
    public bool ExpectAbstain => RelevantDocumentIds.Count == 0;
}

/// <summary>The manifest that pins the gold set: case count, file hash, corpus fingerprint and K.</summary>
internal sealed record GoldSetManifest(string Name, int CaseCount, string JsonlSha256, string CorpusFingerprint, int K, string Created);

/// <summary>Where the gold set and its manifest are read from.</summary>
internal sealed record BaselinePaths(string GoldSetPath)
{
    public const string GoldSetName = "smartdocs-hr";

    public string ManifestPath => Path.Combine(
        Path.GetDirectoryName(Path.GetFullPath(GoldSetPath)) ?? ".",
        Path.GetFileNameWithoutExtension(GoldSetPath) + ".manifest.json");

    /// <summary>The copies placed next to the sample at build time.</summary>
    public static BaselinePaths NextToApp() =>
        new(Path.Combine(AppContext.BaseDirectory, "eval-sets", GoldSetName + ".jsonl"));

    /// <summary>The checked-in files under <c>data/eval-sets</c> of a repository checkout.</summary>
    public static BaselinePaths InRepository(string repositoryRoot) =>
        new(Path.Combine(repositoryRoot, "data", "eval-sets", GoldSetName + ".jsonl"));
}

/// <summary>Raised when the gold set, its manifest and the corpus do not agree.</summary>
internal sealed class BaselineDataException(string message) : Exception(message);

/// <summary>
/// A loaded gold set, checked against its manifest and against the sample's corpus
/// before any case runs: a baseline measured on data nobody pinned measures nothing.
/// </summary>
internal sealed record BaselineData(
    string Name,
    GoldSetManifest Manifest,
    string GoldSetSha256,
    IReadOnlyList<GoldCase> Cases,
    IReadOnlyList<DocumentChunk> Corpus,
    string CorpusFingerprint)
{
    public static BaselineData Load(BaselinePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!File.Exists(paths.GoldSetPath))
        {
            throw new BaselineDataException($"no gold set at {paths.GoldSetPath}.");
        }
        if (!File.Exists(paths.ManifestPath))
        {
            throw new BaselineDataException($"no manifest at {paths.ManifestPath}.");
        }

        var corpus = HrCorpus.BuildChunks();
        var documentIds = corpus.Select(c => c.DocumentId).ToHashSet(StringComparer.Ordinal);
        var cases = new List<GoldCase>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(paths.GoldSetPath, Encoding.UTF8).Where(l => l.Trim().Length > 0))
        {
            GoldCase? gold;
            try
            {
                gold = JsonSerializer.Deserialize(line, BaselineJsonContext.Default.GoldCase);
            }
            catch (JsonException ex)
            {
                throw new BaselineDataException($"{paths.GoldSetPath}: not a valid case: {ex.Message}");
            }
            if (gold is null || !ids.Add(gold.Id))
            {
                throw new BaselineDataException($"{paths.GoldSetPath}: an empty or duplicate case id.");
            }
            if (gold.RelevantDocumentIds.FirstOrDefault(d => !documentIds.Contains(d)) is { } unknown)
            {
                throw new BaselineDataException($"case '{gold.Id}' names '{unknown}', which is not in the corpus.");
            }
            cases.Add(gold);
        }

        GoldSetManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(File.ReadAllText(paths.ManifestPath, Encoding.UTF8), BaselineJsonContext.Default.GoldSetManifest)
                ?? throw new BaselineDataException($"manifest {paths.ManifestPath} is empty.");
        }
        catch (JsonException ex)
        {
            throw new BaselineDataException($"manifest {paths.ManifestPath} is not valid: {ex.Message}");
        }

        var hash = HashFile(paths.GoldSetPath);
        var fingerprint = HrCorpus.Fingerprint(corpus);
        var problems = new List<string>();
        if (manifest.CaseCount != cases.Count)
        {
            problems.Add($"the manifest says {manifest.CaseCount} cases, the file holds {cases.Count}");
        }
        if (!string.Equals(manifest.JsonlSha256, hash, StringComparison.Ordinal))
        {
            problems.Add("the gold-set file does not hash to the manifest's jsonlSha256");
        }
        if (!string.Equals(manifest.CorpusFingerprint, fingerprint, StringComparison.Ordinal))
        {
            problems.Add("the corpus fingerprint differs: the set was written for another corpus");
        }
        if (problems.Count > 0)
        {
            throw new BaselineDataException($"the gold set does not match its manifest: {string.Join("; ", problems)}.");
        }
        return new BaselineData(manifest.Name, manifest, hash, cases, corpus, fingerprint);
    }

    /// <summary>SHA-256 of the file with CRLF normalized to LF (the manifest's convention).</summary>
    public static string HashFile(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(GoldCase))]
[JsonSerializable(typeof(GoldSetManifest))]
internal sealed partial class BaselineJsonContext : JsonSerializerContext;
