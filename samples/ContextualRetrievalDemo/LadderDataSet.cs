using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Evaluation.Runs;
using SmartDocs.Ingestion.Chunking;

namespace RagInDotNet.Samples.ContextualRetrievalDemo;

/// <summary>Where the ladder's corpus, gold set and manifest live.</summary>
/// <param name="CorpusDirectory">The folder of <c>*.md</c> documents.</param>
/// <param name="GoldSetPath">The <c>contextual-ladder.jsonl</c> file; its manifest sits beside it.</param>
internal sealed record LadderPaths(string CorpusDirectory, string GoldSetPath)
{
    /// <summary><c>x.jsonl</c> → <c>x.manifest.json</c>, as for the HR set.</summary>
    public string ManifestPath =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(GoldSetPath)) ?? ".",
            Path.GetFileNameWithoutExtension(GoldSetPath) + ".manifest.json");

    /// <summary>The checked-in files under a repository root.</summary>
    public static LadderPaths InRepository(string repositoryRoot) => new(
        Path.Combine(repositoryRoot, "data", "ladder", "corpus"),
        Path.Combine(repositoryRoot, "data", "eval-sets", LadderCorpusTemplate.GoldSetName + ".jsonl"));

    /// <summary>The copies placed next to the sample at build time.</summary>
    public static LadderPaths NextToApp() => new(
        Path.Combine(AppContext.BaseDirectory, "ladder", "corpus"),
        Path.Combine(AppContext.BaseDirectory, "ladder", LadderCorpusTemplate.GoldSetName + ".jsonl"));
}

/// <summary>The manifest that pins the ladder gold set: the same format as the HR set's.</summary>
internal sealed record LadderManifest(string Name, int CaseCount, string JsonlSha256, string CorpusFingerprint, int K, string Created);

/// <summary>One line of <c>contextual-ladder.jsonl</c>.</summary>
internal sealed record LadderCaseLine(
    string Id, string Question, IReadOnlyList<PassageQrel> RelevantPassages, string ReferenceAnswer, IReadOnlyList<string> Tags);

/// <summary>Raised when the ladder data is missing, malformed, or does not match its manifest.</summary>
internal sealed class LadderDataException(string message) : Exception(message);

/// <summary>
/// The ladder's corpus, gold set and manifest, loaded and checked: the case
/// count, the gold-set hash, the corpus fingerprint and K must all match the
/// manifest, and every qrel must name a section that exists in the corpus.
/// </summary>
internal sealed class LadderDataSet
{
    /// <summary>Chunk slots inspected per question (the manifest's <c>k</c>).</summary>
    public const int K = 5;

    /// <summary>The chunk budget. The corpus is written so that every paragraph is one chunk.</summary>
    public const int ChunkSize = 400;

    private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private LadderDataSet(
        IReadOnlyList<Document> documents, IReadOnlyList<DocumentChunk> plainChunks,
        IReadOnlyList<LadderCaseLine> cases, LadderManifest manifest, string goldSetSha256, string corpusFingerprint)
    {
        Documents = documents;
        PlainChunks = plainChunks;
        Cases = cases;
        Manifest = manifest;
        GoldSetSha256 = goldSetSha256;
        CorpusFingerprint = corpusFingerprint;
    }

    public IReadOnlyList<Document> Documents { get; }

    /// <summary>Rung 1's chunks: <see cref="CreatePlainChunker"/> over <see cref="Documents"/>.</summary>
    public IReadOnlyList<DocumentChunk> PlainChunks { get; }

    public IReadOnlyList<LadderCaseLine> Cases { get; }

    public LadderManifest Manifest { get; }

    public string GoldSetSha256 { get; }

    public string CorpusFingerprint { get; }

    /// <summary>
    /// The chunker every rung starts from: <see cref="RecursiveCharacterChunker"/>
    /// on paragraph boundaries, with each chunk's section path stamped.
    /// </summary>
    public static IChunker CreatePlainChunker() =>
        new SectionLocatorChunker(new RecursiveCharacterChunker(ChunkSize, ["\n\n", "\n", ". ", " "]));

    /// <summary>Load and check the data at <paramref name="paths"/>.</summary>
    public static LadderDataSet Load(LadderPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var documents = ReadCorpus(paths.CorpusDirectory);
        var chunks = Chunk(documents);
        var cases = ReadCases(paths.GoldSetPath, chunks);
        var hash = HashFile(paths.GoldSetPath);
        var fingerprint = Fingerprint(chunks);

        if (!File.Exists(paths.ManifestPath))
        {
            throw new LadderDataException($"no manifest at {paths.ManifestPath}; write one with --write-data after reviewing the set.");
        }
        LadderManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<LadderManifest>(File.ReadAllText(paths.ManifestPath), ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new LadderDataException($"manifest {paths.ManifestPath} is not valid: {ex.Message}");
        }
        if (manifest is null)
        {
            throw new LadderDataException($"manifest {paths.ManifestPath} is empty.");
        }

        var problems = new List<string>();
        var name = Path.GetFileNameWithoutExtension(paths.GoldSetPath);
        if (!string.Equals(manifest.Name, name, StringComparison.Ordinal))
        {
            problems.Add($"name '{manifest.Name}' is not '{name}'");
        }
        if (manifest.CaseCount != cases.Count)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"case count {manifest.CaseCount} but the file holds {cases.Count}"));
        }
        if (!string.Equals(manifest.JsonlSha256, hash, StringComparison.Ordinal))
        {
            problems.Add($"jsonl hash {manifest.JsonlSha256} but the file hashes to {hash}");
        }
        if (!string.Equals(manifest.CorpusFingerprint, fingerprint, StringComparison.Ordinal))
        {
            problems.Add("the corpus fingerprint differs: the set was written for another corpus");
        }
        if (manifest.K != K)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"K={manifest.K} but the ladder uses K={K}"));
        }
        if (problems.Count > 0)
        {
            throw new LadderDataException(
                $"gold set {paths.GoldSetPath} does not match its manifest: {string.Join("; ", problems)}.");
        }
        return new LadderDataSet(documents, chunks, cases, manifest, hash, fingerprint);
    }

    /// <summary>Write the manifest for the files at <paramref name="paths"/>, keeping an existing creation date.</summary>
    public static LadderManifest WriteManifest(LadderPaths paths, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var chunks = Chunk(ReadCorpus(paths.CorpusDirectory));
        var cases = ReadCases(paths.GoldSetPath, chunks);
        var created = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (File.Exists(paths.ManifestPath))
        {
            try
            {
                created = JsonSerializer.Deserialize<LadderManifest>(File.ReadAllText(paths.ManifestPath), ReadOptions)?.Created ?? created;
            }
            catch (JsonException)
            {
                // A broken manifest is replaced; keep today's date.
            }
        }
        var manifest = new LadderManifest(
            Path.GetFileNameWithoutExtension(paths.GoldSetPath), cases.Count, HashFile(paths.GoldSetPath), Fingerprint(chunks), K, created);
        File.WriteAllText(paths.ManifestPath, JsonSerializer.Serialize(manifest, ManifestOptions).ReplaceLineEndings("\n") + "\n",
            LadderCorpusTemplate.Utf8);
        return manifest;
    }

    /// <summary>
    /// SHA-256 over the chunked corpus: every chunk's id, document id and text,
    /// in the canonical form the HR set's fingerprint uses.
    /// </summary>
    public static string Fingerprint(IReadOnlyList<DocumentChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        var canonical = new StringBuilder();
        foreach (var chunk in chunks)
        {
            canonical.Append("chunk|").Append(chunk.ChunkId).Append('|').Append(chunk.DocumentId)
                .Append('|').Append(chunk.Text).Append('\n');
        }
        return Sha256(canonical.ToString());
    }

    /// <summary>SHA-256 of a text file with CRLF normalized to LF, so a Windows checkout hashes like Linux.</summary>
    public static string HashFile(string path) =>
        Sha256(File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal));

    private static string Sha256(string text) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static List<Document> ReadCorpus(string directory)
    {
        if (!Directory.Exists(directory))
        {
            throw new LadderDataException($"no ladder corpus at {directory}.");
        }
        var documents = new List<Document>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.md").Order(StringComparer.Ordinal))
        {
            var content = File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal);
            var id = Path.GetFileNameWithoutExtension(path);
            var titleLine = content.Split('\n', 2)[0];
            if (!titleLine.StartsWith("# ", StringComparison.Ordinal))
            {
                throw new LadderDataException($"{path}: the first line must be the '# ' title.");
            }
            var title = titleLine[2..].Trim();
            var area = id.Split('-', 2)[0] switch
            {
                "hr" => "HR",
                "it" => "IT",
                "fin" => "Finance",
                "fac" => "Facilities",
                _ => "Other",
            };
            var metadata = new DocumentMetadata(
                Id: id, Silo: "contextual-ladder", Department: area, Office: "Contoso", ConfidentialityLevel: "Internal",
                DocumentType: "Policy", FiscalYear: 2026, Author: "SmartDocs (synthetic)", LastModified: new DateOnly(2026, 11, 19),
                Title: title);
            documents.Add(new Document(metadata, content, "data/ladder/corpus/" + Path.GetFileName(path)));
        }
        if (documents.Count == 0)
        {
            throw new LadderDataException($"the ladder corpus at {directory} holds no documents.");
        }
        return documents;
    }

    private static List<DocumentChunk> Chunk(IReadOnlyList<Document> documents) =>
        ChunkAllAsync(CreatePlainChunker(), documents).GetAwaiter().GetResult();

    /// <summary>Run <paramref name="chunker"/> over every document, in order.</summary>
    public static async Task<List<DocumentChunk>> ChunkAllAsync(
        IChunker chunker, IReadOnlyList<Document> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunker);
        ArgumentNullException.ThrowIfNull(documents);
        var chunks = new List<DocumentChunk>();
        foreach (var document in documents)
        {
            await foreach (var chunk in chunker.ChunkAsync(document, cancellationToken).ConfigureAwait(false))
            {
                chunks.Add(chunk);
            }
        }
        return chunks;
    }

    private static List<LadderCaseLine> ReadCases(string path, IReadOnlyList<DocumentChunk> chunks)
    {
        if (!File.Exists(path))
        {
            throw new LadderDataException($"no ladder gold set at {path}.");
        }
        var sections = chunks
            .Select(c => (c.DocumentId, c.Locator?.SectionPath))
            .ToHashSet();
        var cases = new List<LadderCaseLine>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int lineNumber = 0;
        foreach (var raw in File.ReadLines(path, Encoding.UTF8))
        {
            lineNumber++;
            if (raw.Trim().Length == 0)
            {
                continue;
            }
            var where = string.Create(CultureInfo.InvariantCulture, $"{path}:{lineNumber}");
            LadderCaseLine? line;
            try
            {
                line = JsonSerializer.Deserialize<LadderCaseLine>(raw, ReadOptions);
            }
            catch (JsonException ex)
            {
                throw new LadderDataException($"{where}: not a valid case: {ex.Message}");
            }
            if (line is null || string.IsNullOrWhiteSpace(line.Id) || string.IsNullOrWhiteSpace(line.Question)
                || line.RelevantPassages is null || line.Tags is null || string.IsNullOrWhiteSpace(line.ReferenceAnswer))
            {
                throw new LadderDataException($"{where}: id, question, relevantPassages, referenceAnswer and tags are all required.");
            }
            if (!seen.Add(line.Id))
            {
                throw new LadderDataException($"{where}: case id '{line.Id}' appears more than once.");
            }
            // One passage per case: passage Recall@K is then a proportion, so the Wilson score interval
            // (an approximation, better behaved than the normal one at small n) applies to it.
            if (line.RelevantPassages.Count != 1)
            {
                throw new LadderDataException($"{where}: case '{line.Id}' must name exactly one relevant passage.");
            }
            foreach (var qrel in line.RelevantPassages)
            {
                if (!sections.Contains((qrel.DocumentId, qrel.SectionPath)))
                {
                    throw new LadderDataException(
                        $"{where}: case '{line.Id}' names a passage not in the corpus: {qrel.DocumentId} / {qrel.SectionPath}.");
                }
            }
            cases.Add(line);
        }
        if (cases.Count == 0)
        {
            throw new LadderDataException($"{path} holds no cases.");
        }
        return cases;
    }
}
