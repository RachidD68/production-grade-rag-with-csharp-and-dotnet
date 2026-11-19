using System.Text;
using Microsoft.Extensions.AI;
using RagInDotNet.Samples.ContextualRetrievalDemo;
using SmartDocs.Evaluation.Runs;

namespace SmartDocs.UnitTests.Samples;

/// <summary>
/// The contextual-retrieval ladder sample: its own 12-document corpus, its
/// 48-case passage-level gold set and manifest, and the four measured rungs.
/// No test asserts that a rung improves on the previous one: the ladder is a
/// measurement, and its numbers are whatever the corpus gives.
/// </summary>
public sealed class ContextualRetrievalDemoTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RAG-in-DotNet.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("RAG-in-DotNet.slnx not found above the test output.");
    }

    private static LadderPaths RepoPaths() => LadderPaths.InRepository(RepoRoot());

    [Fact]
    public void Manifest_matches_the_corpus_and_the_gold_set()
    {
        var data = LadderDataSet.Load(RepoPaths());

        Assert.Equal(LadderCorpusTemplate.GoldSetName, data.Manifest.Name);
        Assert.Equal(48, data.Manifest.CaseCount);
        Assert.Equal(LadderDataSet.K, data.Manifest.K);
        Assert.Equal(LadderDataSet.Fingerprint(data.PlainChunks), data.Manifest.CorpusFingerprint);
        Assert.Equal(LadderDataSet.HashFile(RepoPaths().GoldSetPath), data.Manifest.JsonlSha256);
    }

    [Fact]
    public void Checked_in_data_is_the_rendering_of_the_authoring_table()
    {
        var paths = RepoPaths();
        foreach (var document in LadderCorpusTemplate.Documents)
        {
            var onDisk = File.ReadAllText(Path.Combine(paths.CorpusDirectory, document.Id + ".md"), Encoding.UTF8)
                .Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Equal(LadderCorpusTemplate.RenderMarkdown(document), onDisk);
        }
        Assert.Equal(LadderCorpusTemplate.Documents.Count, Directory.GetFiles(paths.CorpusDirectory, "*.md").Length);
        var gold = File.ReadAllText(paths.GoldSetPath, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(LadderCorpusTemplate.RenderGoldSet(), gold);
    }

    [Fact]
    public void Corpus_has_twelve_synthetic_documents_with_repeated_generic_headings()
    {
        var data = LadderDataSet.Load(RepoPaths());

        Assert.Equal(12, data.Documents.Count);
        Assert.Equal(["Facilities", "Finance", "HR", "IT"], data.Documents.Select(d => d.Metadata.Department).Distinct().Order());
        foreach (var document in data.Documents)
        {
            Assert.Contains(LadderCorpusTemplate.SyntheticNotice, document.Content, StringComparison.Ordinal);
            var sections = data.PlainChunks.Where(c => c.DocumentId == document.Metadata.Id)
                .Select(c => c.Locator?.SectionPath).Distinct().ToList();
            foreach (var heading in LadderCorpusTemplate.GradedHeadings)
            {
                Assert.Contains(heading, sections);
            }
            Assert.True(data.PlainChunks.Count(c => c.DocumentId == document.Metadata.Id) >= 3,
                $"{document.Metadata.Id} must split into at least 3 chunks.");
        }
    }

    [Fact]
    public void Every_chunk_carries_its_section_path_and_offsets()
    {
        var data = LadderDataSet.Load(RepoPaths());

        Assert.All(data.PlainChunks, chunk =>
        {
            Assert.NotNull(chunk.Locator);
            Assert.False(string.IsNullOrEmpty(chunk.Locator.SectionPath), chunk.ChunkId);
            Assert.Equal(chunk.StartCharOffset, chunk.Locator.StartCharOffset);
            Assert.Equal(chunk.EndCharOffset, chunk.Locator.EndCharOffset);
        });
        var limits = data.PlainChunks.Single(c => c.DocumentId == "hr-business-travel" && c.Text.StartsWith("## Limits", StringComparison.Ordinal));
        Assert.Equal("Limits", limits.Locator!.SectionPath);
        var secondParagraph = data.PlainChunks[data.PlainChunks.ToList().IndexOf(limits) + 1];
        Assert.Equal("Limits", secondParagraph.Locator!.SectionPath);
        Assert.DoesNotContain("Limits", secondParagraph.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Gold_set_has_48_cases_with_at_least_four_per_document()
    {
        var data = LadderDataSet.Load(RepoPaths());

        Assert.Equal(48, data.Cases.Count);
        Assert.All(data.Cases, c => Assert.Single(c.RelevantPassages));
        var perDocument = data.Cases.GroupBy(c => c.RelevantPassages[0].DocumentId).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(12, perDocument.Count);
        Assert.All(perDocument.Values, n => Assert.True(n >= 4));
    }

    [Fact]
    public void A_gold_set_edited_after_the_manifest_was_written_is_refused()
    {
        var source = RepoPaths();
        var dir = Directory.CreateTempSubdirectory("ladder-");
        try
        {
            var gold = Path.Combine(dir.FullName, "contextual-ladder.jsonl");
            File.Copy(source.GoldSetPath, gold);
            File.Copy(source.ManifestPath, Path.Combine(dir.FullName, "contextual-ladder.manifest.json"));
            File.AppendAllText(gold, File.ReadLines(source.GoldSetPath).First().Replace("travel-eligibility", "travel-copy", StringComparison.Ordinal) + "\n");

            var ex = Assert.Throws<LadderDataException>(() => LadderDataSet.Load(new LadderPaths(source.CorpusDirectory, gold)));
            Assert.Contains("case count 48 but the file holds 49", ex.Message, StringComparison.Ordinal);
            Assert.Contains("jsonl hash", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static Task<LadderReport> RunOfflineAsync(string? outputDirectory = null) =>
        ContextualLadder.RunAsync(
            LadderDataSet.Load(RepoPaths()),
            new LadderOptions { OutputDirectory = outputDirectory, Clock = new FrozenClock() });

    [Fact]
    public async Task Four_rungs_are_reported_each_over_all_48_cases()
    {
        var report = await RunOfflineAsync();

        Assert.Equal([1, 2, 3, 4], report.Rungs.Select(r => r.Number));
        Assert.All(report.Rungs, rung =>
        {
            Assert.Equal(48, rung.Run.Cases.Count);
            Assert.Equal(48, rung.Metrics.QueryCount);
            Assert.Equal(0, rung.Metrics.UnscoredQueries);
            Assert.Equal(LadderDataSet.K, rung.Metrics.K);
            Assert.Equal(rung.Hits, rung.Run.Cases.Count(c => c.Hit));
            Assert.Equal((double)rung.Hits / 48, rung.Metrics.RecallAtK, 12);
            Assert.InRange(rung.Metrics.RecallAtK, rung.RecallInterval.Lower, rung.RecallInterval.Upper);
        });
        Assert.Null(report.Rungs[0].VersusPrevious);
        foreach (var rung in report.Rungs.Skip(1))
        {
            Assert.NotNull(rung.VersusPrevious);
            Assert.Null(rung.VersusPrevious.IdentityMismatch);
            Assert.Equal(48, rung.VersusPrevious.Pairs.Count);
        }
    }

    [Fact]
    public async Task Every_rung_2_chunk_starts_with_its_document_title()
    {
        var report = await RunOfflineAsync();
        var rung2 = report.Rungs[1];

        Assert.NotEmpty(rung2.IndexedChunks);
        Assert.All(rung2.IndexedChunks, chunk =>
            Assert.StartsWith(chunk.Metadata.Title, chunk.Text, StringComparison.Ordinal));
        Assert.Contains("offline proxy", rung2.Label, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rung_1_is_not_at_the_ceiling_so_the_corpus_can_show_a_difference()
    {
        var report = await RunOfflineAsync();

        Assert.True(report.Rungs[0].Metrics.RecallAtK < 0.95,
            $"rung 1 passage Recall@5 is {report.Rungs[0].Metrics.RecallAtK:F3}; the corpus cannot show a difference.");
    }

    [Fact]
    public async Task Output_is_deterministic_across_two_runs()
    {
        var first = Directory.CreateTempSubdirectory("ladder-a-");
        var second = Directory.CreateTempSubdirectory("ladder-b-");
        try
        {
            var a = await RunOfflineAsync(first.FullName);
            var b = await RunOfflineAsync(second.FullName);

            Assert.Equal(a.ToMarkdown(), b.ToMarkdown());
            var files = Directory.GetFiles(first.FullName).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(5, files.Count); // four run records and the report
            Assert.Equal(files, Directory.GetFiles(second.FullName).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            foreach (var file in files)
            {
                Assert.Equal(File.ReadAllBytes(Path.Combine(first.FullName, file!)), File.ReadAllBytes(Path.Combine(second.FullName, file!)));
            }
            foreach (var rung in a.Rungs)
            {
                var read = await JsonlEvalRunReader.ReadAsync(rung.RecordPath!);
                Assert.Equal(rung.Run.Identity, read.Identity);
                Assert.Equal(rung.Run.Cases.Select(c => c.Hit), read.Cases.Select(c => c.Hit));
            }
        }
        finally
        {
            first.Delete(recursive: true);
            second.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Report_is_titled_as_an_offline_proxy_and_not_a_reproduction()
    {
        var report = await RunOfflineAsync();
        var markdown = report.ToMarkdown();

        Assert.Equal("SmartDocs measurement (offline proxy), not a reproduction of Anthropic's 35 / 49 / 67 % result.", report.Title);
        Assert.Contains(report.Title, markdown, StringComparison.Ordinal);
        foreach (var rung in report.Rungs)
        {
            Assert.Contains(rung.Label, markdown, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Configured_mode_uses_the_contextual_chunker_and_the_llm_reranker()
    {
        var chat = new ScriptedChatClient();
        var report = await ContextualLadder.RunAsync(
            LadderDataSet.Load(RepoPaths()),
            new LadderOptions { Mode = ContextualizerMode.Configured, Chat = chat, ChatLabel = "scripted", Clock = new FrozenClock() });

        Assert.All(report.Rungs[1].IndexedChunks, chunk =>
            Assert.StartsWith(ScriptedChatClient.Context, chunk.Text, StringComparison.Ordinal));
        Assert.Contains("llm-as-judge", report.Rungs[3].Label, StringComparison.Ordinal);
        Assert.True(chat.RerankCalls > 0);
        Assert.DoesNotContain("offline proxy", report.Title, StringComparison.Ordinal);
    }

    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);

        public override long GetTimestamp() => 0;
    }

    /// <summary>Answers the contextual-chunk prompt with a fixed sentence and the rerank prompt with a score.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        public const string Context = "Scripted context.";

        public int RerankCalls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var prompt = string.Concat(messages.Select(m => m.Text));
            if (prompt.Contains("<chunk>", StringComparison.Ordinal))
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Context)));
            }
            RerankCalls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "0.5")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
