using System.Text;
using RagInDotNet.Samples.ContextualRetrievalDemo;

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
}
