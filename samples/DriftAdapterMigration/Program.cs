// Chapter 22 — Drift-Adapter Migration (a controlled alignment experiment).
//
// A small SmartDocs corpus is indexed with an "old" embedder. A "new" embedder
// then replaces it. The new model is deliberately NOT an exact rotation of the old
// one: it re-hashes part of the vocabulary into different buckets (so collisions
// change), mixes that with the old signal, rotates the result and adds a small
// per-text perturbation. No orthogonal map can line the two spaces up exactly, so
// whatever the Drift-Adapter recovers is an approximation, measured — not
// guaranteed by construction.
//
// Protocol:
//   1. Training pairs are 4 x 64 = 256 synthetic texts drawn from the domain
//      vocabulary. The 8 index documents and the 5 gold queries are NOT among them.
//   2. Training on the 8 index documents alone is shown to be refused: 8 pairs in
//      64 dimensions leave the map unidentified on 56 of them.
//   3. The adapter's fit is reported on the training pairs AND on the held-out
//      index documents (relative residual ||AR - B||_F / ||B||_F, mean cosine).
//   4. Four retrieval rows: pre-upgrade (old query / old index), mismatched (new
//      query / old index), adapter (new query / old index mapped by the adapter;
//      every index document is held out) and the full re-embed ceiling.
//
// This is a toy: bag-of-words stubs, 64 dimensions, 8 documents, 5 queries.
// Recall@1 over 5 queries moves in steps of 20 points, so read the MRR and the
// held-out residual too. It shows the protocol, not the numbers a real model pair
// will give; for a real upgrade, run the same protocol on your own held-out
// documents and queries, and keep the shadow-index re-embed as the reference path.
//
// Deterministic and offline: both embedders are stable FNV-1a stubs, so the
// printed numbers reproduce run to run with no model or API key.
//
// Run:
//   dotnet run --project samples/Ch22_DriftAdapterMigration

using System.Text.RegularExpressions;
using SmartDocs.Operations;

const int Dimensions = 64;
const int PairsPerDimension = 4;
const int K = 1;

Console.WriteLine("=== Ch22: Drift-Adapter Migration — held-out experiment (offline) ===");
Console.WriteLine();

// --- Index corpus: 8 short SmartDocs snippets, each its own "document". ---------
string[] corpus =
[
    "Employees receive twenty paid vacation days per fiscal year accrued monthly.",
    "Sick leave is unlimited for employees in good standing with manager approval.",
    "The retrieval service embeds the query then searches the vector index for matches.",
    "Vector databases store dense embeddings and rank candidates by cosine similarity.",
    "Quarterly financial reports are filed with the finance department by each office.",
    "The Casablanca office handles regional contracts and legal document review.",
    "Re-chunking shifts boundaries so old chunks must be deleted before re-indexing.",
    "A drift adapter learns a rotation from an old embedding model to a new one.",
];

// Five gold queries, each mapped to the index of its single relevant document.
(string Query, int Relevant)[] gold =
[
    ("how many vacation days do employees get", 0),
    ("what is the sick leave policy", 1),
    ("how does the retrieval service find matches", 2),
    ("where are quarterly financial reports filed", 4),
    ("what does a drift adapter learn", 7),
];

// --- Two embedders. The new one is non-isometric (see header). ------------------
var rotation = BuildRotation(Dimensions);

float[] EmbedOld(string text) => BagOfWords(text, Dimensions, OldHashBasis);

float[] EmbedNew(string text)
{
    var shared = BagOfWords(text, Dimensions, OldHashBasis);   // signal the models share
    var rehashed = BagOfWords(text, Dimensions, NewHashBasis); // different buckets/collisions
    var mixed = new float[Dimensions];
    for (int i = 0; i < Dimensions; i++)
    {
        mixed[i] = (0.8f * shared[i]) + (0.6f * rehashed[i]);
    }

    var rotated = Multiply(rotation, Normalize(mixed));
    var noise = Perturbation(text, Dimensions, magnitude: 0.15f);
    for (int i = 0; i < Dimensions; i++)
    {
        rotated[i] += noise[i];
    }

    return Normalize(rotated);
}

// --- Training pairs: synthetic texts, disjoint from the index and the queries. --
var trainingTexts = BuildTrainingTexts(
    corpus.Concat(gold.Select(g => g.Query)),
    count: PairsPerDimension * Dimensions,
    excluded: [.. corpus, .. gold.Select(g => g.Query)]);

// --- Step 1: the guard — 8 index documents are not enough pairs. ----------------
var adapter = new DriftAdapter(minimumPairsPerDimension: PairsPerDimension);
try
{
    adapter.Train(Pairs(corpus, EmbedOld), Pairs(corpus, EmbedNew));
    Console.WriteLine("[guard] unexpected: training on the 8 index documents was accepted.");
}
catch (ArgumentException ex)
{
    Console.WriteLine($"[guard] training on the {corpus.Length} index documents is refused:");
    Console.WriteLine($"        {ex.Message.Split(". ")[0]}.");
}

Console.WriteLine();

// --- Step 2: train on the synthetic pairs, measure on held-out documents. -------
var trainingFit = adapter.Train(Pairs(trainingTexts, EmbedOld), Pairs(trainingTexts, EmbedNew));
var heldOutFit = adapter.Evaluate(Pairs(corpus, EmbedOld), Pairs(corpus, EmbedNew));

Console.WriteLine($"Training pairs: {trainingFit.PairCount} synthetic texts | dimension {trainingFit.Dimension} | effective rank {trainingFit.EffectiveRank}");
Console.WriteLine($"{"fit",-28}{"rel. residual",15}{"mean cos",10}{"min cos",10}");
Console.WriteLine(new string('-', 63));
Console.WriteLine($"{"training pairs (in-sample)",-28}{trainingFit.RelativeResidual,15:F3}{trainingFit.MeanCosine,10:F3}{trainingFit.MinCosine,10:F3}");
Console.WriteLine($"{"held-out index documents",-28}{heldOutFit.RelativeResidual,15:F3}{heldOutFit.MeanCosine,10:F3}{heldOutFit.MinCosine,10:F3}");
Console.WriteLine();

// --- Step 3: retrieval on the held-out index and queries. -----------------------
var oldIndex = corpus.Select(EmbedOld).ToArray();
var adaptedIndex = oldIndex.Select(v => adapter.Apply(v)).ToArray(); // index-side mode
var reembeddedIndex = corpus.Select(EmbedNew).ToArray();

var oldQueries = gold.Select(g => EmbedOld(g.Query)).ToArray();
var newQueries = gold.Select(g => EmbedNew(g.Query)).ToArray();

var rows = new (string Name, float[][] Queries, float[][] Index)[]
{
    ("pre-upgrade: old q / old index", oldQueries, oldIndex),
    ("mismatched: new q / old index", newQueries, oldIndex),
    ("adapter: new q / adapted index", newQueries, adaptedIndex),
    ("full re-embed: new q / new index", newQueries, reembeddedIndex),
};

Console.WriteLine($"Index: {corpus.Length} documents (all held out) | Gold queries: {gold.Length} (held out)");
Console.WriteLine($"{"strategy",-36}{$"recall@{K}",10}{"MRR",8}");
Console.WriteLine(new string('-', 54));
foreach (var (name, queries, index) in rows)
{
    var (recall, mrr) = Score(queries, index, gold, K);
    Console.WriteLine($"{name,-36}{recall,10:P0}{mrr,8:F3}");
}

// Query-side mode (the Drift-Adapter paper's setting): map the new query back into
// the old space and keep the old index. R is orthogonal, so the ranking is the same.
var bridgedQueries = newQueries.Select(q => adapter.ApplyInverse(q)).ToArray();
var (bridgedRecall, bridgedMrr) = Score(bridgedQueries, oldIndex, gold, K);
Console.WriteLine();
Console.WriteLine($"query-side mode (ApplyInverse on the query, old index kept): recall@{K} {bridgedRecall:P0}, MRR {bridgedMrr:F3}");
Console.WriteLine();
Console.WriteLine("A controlled experiment on stub embedders, not a benchmark: repeat it on your own");
Console.WriteLine("held-out documents and queries before trusting an adapter over a full re-embed.");
return 0;

// --- Helpers -------------------------------------------------------------------

static ReadOnlyMemory<float>[] Pairs(IEnumerable<string> texts, Func<string, float[]> embed) =>
    texts.Select(t => new ReadOnlyMemory<float>(embed(t))).ToArray();

static (double Recall, double Mrr) Score(float[][] queries, float[][] index, (string Query, int Relevant)[] gold, int k)
{
    int hits = 0;
    double reciprocal = 0;
    for (int q = 0; q < queries.Length; q++)
    {
        var ranked = Enumerable.Range(0, index.Length)
            .Select(i => (Doc: i, Score: Cosine(queries[q], index[i])))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Doc)
            .Select(x => x.Doc)
            .ToList();
        int rank = ranked.IndexOf(gold[q].Relevant) + 1;
        if (rank <= k)
        {
            hits++;
        }

        reciprocal += 1.0 / rank;
    }

    return ((double)hits / queries.Length, reciprocal / queries.Length);
}

// Synthetic training texts: 8 words each, drawn deterministically from the domain
// vocabulary plus general office words. Any text that happens to equal an index
// document or a gold query is skipped, so evaluation stays held out.
static string[] BuildTrainingTexts(IEnumerable<string> domainTexts, int count, HashSet<string> excluded)
{
    string[] general =
    [
        "policy", "team", "budget", "meeting", "travel", "contract", "client", "review",
        "laptop", "security", "audit", "invoice", "payroll", "benefit", "training", "manager",
        "office", "remote", "approval", "deadline", "project", "release", "incident", "backup",
        "server", "cluster", "latency", "token", "prompt", "model", "search", "ranking",
        "chunk", "metadata", "tenant", "region", "archive", "retention", "deletion", "request",
        "customer", "support", "escalation", "schedule", "holiday", "overtime", "salary", "bonus",
        "pension", "insurance", "health", "dental", "vision", "parental", "onboarding", "offboarding",
        "handbook", "guideline", "standard", "compliance", "privacy", "consent", "export", "import",
        "vendor", "procurement", "license", "renewal", "forecast", "revenue", "expense", "receipt",
        "warehouse", "shipment", "inventory", "supplier", "quality", "safety", "hazard", "training",
        "mentor", "promotion", "appraisal", "feedback", "survey", "workshop", "seminar", "badge",
        "parking", "cafeteria", "printer", "network", "firewall", "password", "account", "access",
        "dashboard", "metric", "alert", "outage", "rollback", "deployment", "pipeline", "gateway",
        "storage", "replica", "shard", "snapshot", "migration", "upgrade", "version", "schema",
    ];
    var vocabulary = domainTexts
        .SelectMany(t => WordRegex().Matches(t.ToLowerInvariant()).Select(m => m.Value))
        .Concat(general)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToList();

    // A hashed bag-of-words leaves a bucket dead if no word lands in it, and the
    // adapter's rank guard (rightly) refuses pairs that do not span every dimension.
    // Top up with synthetic tokens until each old-model bucket is hit at least twice.
    var hitsPerBucket = new int[Dimensions];
    foreach (var word in vocabulary)
    {
        hitsPerBucket[Fnv1a(word, OldHashBasis) % Dimensions]++;
    }

    for (int n = 0; hitsPerBucket.Any(h => h < 2); n++)
    {
        var token = $"term{n:000}";
        uint bucket = Fnv1a(token, OldHashBasis) % Dimensions;
        if (hitsPerBucket[bucket] < 2)
        {
            vocabulary.Add(token);
            hitsPerBucket[bucket]++;
        }
    }

    var texts = new List<string>(count);
    uint state = 0x9E3779B9;
    while (texts.Count < count)
    {
        var words = new string[8];
        for (int w = 0; w < words.Length; w++)
        {
            state = XorShift(state);
            words[w] = vocabulary[(int)(state % (uint)vocabulary.Count)];
        }

        var text = string.Join(' ', words);
        if (!excluded.Contains(text))
        {
            texts.Add(text);
        }
    }

    return [.. texts];
}

// Deterministic FNV-1a bag-of-words embedder; the hash basis picks the bucket layout.
static float[] BagOfWords(string text, int dims, uint basis)
{
    var vec = new float[dims];
    foreach (Match m in WordRegex().Matches(text.ToLowerInvariant()))
    {
        vec[(int)(Fnv1a(m.Value, basis) % (uint)dims)] += 1f;
    }

    return Normalize(vec);
}

// A small, deterministic per-text perturbation (the part of the new model that no
// linear map of the old one explains). Uniform in [-1, 1] per component, scaled so
// the perturbation's norm is about `magnitude`.
static float[] Perturbation(string text, int dims, float magnitude)
{
    var v = new float[dims];
    uint state = Fnv1a(text, 0xA5A5A5A5) | 1u;
    float scale = magnitude * MathF.Sqrt(3f / dims);
    for (int i = 0; i < dims; i++)
    {
        state = XorShift(state);
        v[i] = scale * ((state / (float)uint.MaxValue * 2f) - 1f);
    }

    return v;
}

// A fixed, deterministic rotation: Givens rotations over dimension pairs by a
// constant angle, so the matrix is identical every run.
static float[,] BuildRotation(int dims)
{
    var m = new float[dims, dims];
    for (int i = 0; i < dims; i++)
    {
        m[i, i] = 1f;
    }

    const float Angle = 1.2f; // radians, ~69°: large enough that mismatched vectors no longer line up
    var c = MathF.Cos(Angle);
    var s = MathF.Sin(Angle);
    for (int i = 0; i + 1 < dims; i += 2)
    {
        // Rotate the (i, i+1) plane.
        var rii = m[i, i];
        var ri1 = m[i, i + 1];
        var r1i = m[i + 1, i];
        var r11 = m[i + 1, i + 1];
        m[i, i] = c * rii - s * r1i;
        m[i, i + 1] = c * ri1 - s * r11;
        m[i + 1, i] = s * rii + c * r1i;
        m[i + 1, i + 1] = s * ri1 + c * r11;
    }

    return m;
}

static float[] Multiply(float[,] matrix, float[] v)
{
    int n = v.Length;
    var result = new float[n];
    for (int i = 0; i < n; i++)
    {
        float acc = 0f;
        for (int j = 0; j < n; j++)
        {
            acc += matrix[i, j] * v[j];
        }

        result[i] = acc;
    }

    return result;
}

static float[] Normalize(float[] v)
{
    var mag = MathF.Sqrt(v.Sum(x => x * x));
    if (mag > 1e-8f)
    {
        for (int i = 0; i < v.Length; i++)
        {
            v[i] /= mag;
        }
    }

    return v;
}

static float Cosine(float[] a, float[] b)
{
    float dot = 0f, ma = 0f, mb = 0f;
    for (int i = 0; i < a.Length; i++)
    {
        dot += a[i] * b[i];
        ma += a[i] * a[i];
        mb += b[i] * b[i];
    }

    var denom = MathF.Sqrt(ma) * MathF.Sqrt(mb);
    return denom > 1e-8f ? dot / denom : 0f;
}

static uint Fnv1a(string s, uint basis)
{
    uint hash = basis;
    foreach (var ch in s)
    {
        hash ^= ch;
        hash *= 16777619;
    }

    return hash;
}

static uint XorShift(uint x)
{
    x ^= x << 13;
    x ^= x >> 17;
    x ^= x << 5;
    return x;
}

internal static partial class Program
{
    // The standard FNV-1a offset basis (the old model) and a different basis that
    // re-buckets words (the part of the new model that is genuinely new).
    private const uint OldHashBasis = 2166136261;
    private const uint NewHashBasis = 0x01000193 ^ 0x5bd1e995;

    [GeneratedRegex(@"[a-z0-9][a-z0-9\-]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();
}
