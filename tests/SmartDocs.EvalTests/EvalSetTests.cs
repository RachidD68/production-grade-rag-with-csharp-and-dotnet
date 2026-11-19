using RagInDotNet.Tools.EvalRunner;
using static SmartDocs.EvalTests.TestSupport;

namespace SmartDocs.EvalTests;

/// <summary>The gold set as data: data/eval-sets/*.jsonl pinned by a manifest.</summary>
public sealed class EvalSetTests
{
    private static string CommittedSet() => Path.Combine(RepoRoot(), "data", "eval-sets", "smartdocs-hr.jsonl");

    /// <summary>Copy the committed set and manifest into a temp dir, optionally changing the jsonl text.</summary>
    private static string CopySet(TempDir dir, Func<string, string>? editJsonl = null, Func<string, string>? editManifest = null)
    {
        var jsonl = dir.File("smartdocs-hr.jsonl");
        File.WriteAllText(jsonl, (editJsonl ?? (t => t))(File.ReadAllText(CommittedSet())));
        File.WriteAllText(
            dir.File("smartdocs-hr.manifest.json"),
            (editManifest ?? (t => t))(File.ReadAllText(EvalSetLoader.ManifestPathFor(CommittedSet()))));
        return jsonl;
    }

    private static async Task<(int Code, string Output, string Error)> RunAsync(EvalOptions options)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await EvalCommand.RunAsync(options, EvalClients.Offline(), output, error);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public void The_committed_set_matches_its_manifest()
    {
        var set = EvalSetLoader.Load(CommittedSet(), EvalCorpus.BuildChunks());

        Assert.Equal("smartdocs-hr", set.Name);
        Assert.Equal(40, set.Manifest.CaseCount);
        Assert.Equal(set.Cases.Count, set.Manifest.CaseCount);
        Assert.Equal(EvalCorpus.K, set.Manifest.K);
        Assert.Equal("2026-11-19", set.Manifest.Created);
        Assert.Equal(EvalCorpus.CorpusFingerprint(EvalCorpus.BuildChunks()), set.Manifest.CorpusFingerprint);
        Assert.True(set.Cases.Count(c => !c.ExpectAbstain) >= 30);
        Assert.All(set.Cases.Where(c => c.ExpectAbstain), c => Assert.Contains(EvalCase.UnanswerableTag, c.Tags));
    }

    [Fact]
    public void The_runner_ships_the_same_set_it_loads_by_default()
    {
        Assert.True(File.Exists(EvalSetLoader.DefaultPath), EvalSetLoader.DefaultPath);
        Assert.Equal(EvalSetLoader.HashJsonl(CommittedSet()), EvalSetLoader.HashJsonl(EvalSetLoader.DefaultPath));
    }

    [Fact]
    public void The_hash_ignores_CRLF_line_endings()
    {
        using var dir = new TempDir();
        var crlf = CopySet(dir, t => t.Replace("\n", "\r\n", StringComparison.Ordinal));

        Assert.Equal(EvalSetLoader.HashJsonl(CommittedSet()), EvalSetLoader.HashJsonl(crlf));
        Assert.Equal(40, EvalSetLoader.Load(crlf, EvalCorpus.BuildChunks()).Cases.Count);
    }

    [Fact]
    public void An_edited_case_is_refused_by_hash()
    {
        using var dir = new TempDir();
        var path = CopySet(dir, t => t.Replace("twenty paid vacation days", "thirty paid vacation days", StringComparison.Ordinal));

        var ex = Assert.Throws<EvalSetException>(() => EvalSetLoader.Load(path, EvalCorpus.BuildChunks()));
        Assert.Contains("jsonl hash", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dropped_case_is_refused_by_count_and_hash()
    {
        using var dir = new TempDir();
        var path = CopySet(dir, t => string.Join('\n', t.Split('\n').Skip(1)));

        var ex = Assert.Throws<EvalSetException>(() => EvalSetLoader.Load(path, EvalCorpus.BuildChunks()));
        Assert.Contains("case count 40 but the file holds 39", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_set_written_for_another_corpus_is_refused()
    {
        using var dir = new TempDir();
        var path = CopySet(dir);
        var otherCorpus = EvalCorpus.BuildChunks()
            .Select(c => c.DocumentId == "hr-vacation" ? c with { Text = c.Text.Replace("twenty", "twenty-five", StringComparison.Ordinal) } : c)
            .ToList();

        var ex = Assert.Throws<EvalSetException>(() => EvalSetLoader.Load(path, otherCorpus));
        Assert.Contains("corpus fingerprint differs", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_for_another_K_is_refused()
    {
        using var dir = new TempDir();
        var path = CopySet(dir, editManifest: m => m.Replace("\"k\": 5", "\"k\": 10", StringComparison.Ordinal));

        var ex = Assert.Throws<EvalSetException>(() => EvalSetLoader.Load(path, EvalCorpus.BuildChunks()));
        Assert.Contains("K=10", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_manifest_is_refused()
    {
        using var dir = new TempDir();
        var path = CopySet(dir);
        File.Delete(EvalSetLoader.ManifestPathFor(path));

        var ex = Assert.Throws<EvalSetException>(() => EvalSetLoader.Load(path, EvalCorpus.BuildChunks()));
        Assert.Contains("no manifest", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"id":"a","question":"q?","relevantDocumentIds":["hr-nope"],"referenceAnswer":"r","tags":[]}""", "not in the corpus")]
    [InlineData("""{"id":"a","question":"q?","relevantDocumentIds":[],"referenceAnswer":"r","tags":[]}""", "go together")]
    [InlineData("""{"id":"a","question":"q?","relevantDocumentIds":["hr-remote"],"referenceAnswer":"r","tags":["unanswerable"]}""", "go together")]
    [InlineData("""{"id":"a","question":"","relevantDocumentIds":["hr-remote"],"referenceAnswer":"r","tags":[]}""", "required")]
    [InlineData("""{"id":"a","question":"q?","relevantDocumentIds":["hr-remote"],"referenceAnswer":"r","tags":[],"extra":1}""", "not a valid case")]
    [InlineData("""{"id":"remote-days-per-week","question":"q?","relevantDocumentIds":["hr-remote"],"referenceAnswer":"r","tags":[]}""", "more than once")]
    public void Malformed_cases_are_refused_with_their_line(string extraLine, string expected)
    {
        using var dir = new TempDir();
        var path = CopySet(dir, t => t + extraLine + "\n");

        var ex = Assert.Throws<EvalSetException>(() => EvalSetLoader.Load(path, EvalCorpus.BuildChunks()));
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Contains(":41", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_runner_exits_2_on_a_tampered_set_and_runs_no_case()
    {
        using var dir = new TempDir();
        var path = CopySet(dir, t => t.Replace("sixteen weeks", "six weeks", StringComparison.Ordinal));

        var (code, output, error) = await RunAsync(new EvalOptions { Gate = true, BaselinePath = CommittedBaseline(), EvalSetPath = path });

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Contains("EVAL SET: INVALID", error, StringComparison.Ordinal);
        Assert.DoesNotContain("GATE:", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Write_manifest_re_pins_an_edited_set_and_keeps_the_creation_date()
    {
        using var dir = new TempDir();
        var path = CopySet(dir, t => t + """{"id":"extra","question":"How long are records kept?","relevantDocumentIds":["hr-records"],"referenceAnswer":"Records are kept for employment plus three years.","tags":["records"]}""" + "\n");

        var (code, _, _) = await RunAsync(new EvalOptions { WriteManifest = true, EvalSetPath = path });
        var set = EvalSetLoader.Load(path, EvalCorpus.BuildChunks());

        Assert.Equal(ExitCodes.Pass, code);
        Assert.Equal(41, set.Manifest.CaseCount);
        Assert.Equal("2026-11-19", set.Manifest.Created);
    }

    [Fact]
    public void Eval_set_options_parse()
    {
        Assert.True(EvalOptions.TryParse(["--eval-set", "x.jsonl", "--write-manifest"], out var o, out _));

        Assert.Equal("x.jsonl", o.EffectiveEvalSetPath);
        Assert.True(o.WriteManifest);
        Assert.Equal(EvalSetLoader.DefaultPath, new EvalOptions().EffectiveEvalSetPath);
    }
}
