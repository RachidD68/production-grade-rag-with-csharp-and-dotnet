using System.Security.Cryptography;
using System.Text;
using RagInDotNet.Tools.GenerateDataset;

namespace SmartDocs.UnitTests.Tools;

/// <summary>
/// Phase 0 smoke test: the generate-dataset tool must produce a byte-identical
/// dataset across two runs with the same seed. The dataset is the foundation
/// of every chapter eval — it cannot drift.
/// </summary>
public sealed class GenerateDatasetDeterminismTests
{
    [Fact]
    public void Small_dataset_is_deterministic_across_runs()
    {
        // Arrange — two scratch directories.
        var rootA = Path.Combine(Path.GetTempPath(), "rag-tests", Guid.NewGuid().ToString("N"));
        var rootB = Path.Combine(Path.GetTempPath(), "rag-tests", Guid.NewGuid().ToString("N"));

        try
        {
            // Act — run the generator twice with the same seed.
            DatasetGenerator.Run(seed: 42, output: new DirectoryInfo(rootA), DatasetSize.Small);
            DatasetGenerator.Run(seed: 42, output: new DirectoryInfo(rootB), DatasetSize.Small);

            // Assert — file count.
            var filesA = Directory.GetFiles(rootA, "*.md", SearchOption.AllDirectories);
            var filesB = Directory.GetFiles(rootB, "*.md", SearchOption.AllDirectories);
            Assert.Equal(300, filesA.Length);
            Assert.Equal(300, filesB.Length);

            // Assert — every silo populated with the documented count.
            AssertSiloCount(rootA, "hr-policies", 40);
            AssertSiloCount(rootA, "technical-docs", 120);
            AssertSiloCount(rootA, "financial-reports", 30);
            AssertSiloCount(rootA, "legal-contracts", 50);
            AssertSiloCount(rootA, "product-catalog", 30);
            AssertSiloCount(rootA, "release-notes-tickets", 30);

            // Assert — manifests are byte-identical.
            var manifestA = File.ReadAllBytes(Path.Combine(rootA, "manifest.sha256"));
            var manifestB = File.ReadAllBytes(Path.Combine(rootB, "manifest.sha256"));
            Assert.Equal(manifestA, manifestB);

            // Assert — combined-content SHA matches the manifest.
            // (The manifest is the per-file SHA list; we double-check by recomputing.)
            var rebuilt = BuildManifest(rootA);
            var manifestText = Encoding.UTF8.GetString(manifestA);
            foreach (var line in rebuilt)
            {
                Assert.Contains(line, manifestText, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (Directory.Exists(rootA))
            {
                Directory.Delete(rootA, recursive: true);
            }
            if (Directory.Exists(rootB))
            {
                Directory.Delete(rootB, recursive: true);
            }
        }
    }

    [Fact]
    public void Large_dataset_is_5000_documents_in_the_documented_shape_and_deterministic()
    {
        var first = DatasetGenerator.Enumerate(42, DatasetSize.Large).ToList();
        var second = DatasetGenerator.Enumerate(42, DatasetSize.Large).ToList();

        Assert.Equal(5000, first.Count);
        Assert.Equal(
            [("hr-policies", 667), ("technical-docs", 2000), ("financial-reports", 500), ("legal-contracts", 833), ("product-catalog", 500), ("release-notes-tickets", 500)],
            first.GroupBy(d => d.RelativePath[..d.RelativePath.IndexOf('/', StringComparison.Ordinal)]).Select(g => (g.Key, g.Count())));
        Assert.Equal(5000, first.Select(d => d.RelativePath).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("technical-docs/technical-docs-2000.md", first.Last(d => d.RelativePath.StartsWith("technical-docs/", StringComparison.Ordinal)).RelativePath);
        Assert.Equal(first.Select(d => d.RelativePath), second.Select(d => d.RelativePath));
        Assert.True(first.Zip(second).All(p => p.First.Bytes.AsSpan().SequenceEqual(p.Second.Bytes)));
        Assert.All(first, d => Assert.StartsWith("---\nid: ", Encoding.UTF8.GetString(d.Bytes), StringComparison.Ordinal));
        // A different seed is a different corpus.
        Assert.False(first[0].Bytes.AsSpan().SequenceEqual(DatasetGenerator.Enumerate(7, DatasetSize.Large).First().Bytes));
    }

    [Fact]
    public void The_first_documents_of_the_large_corpus_are_the_small_corpus()
    {
        // Same per-silo seeds and generators: the large corpus extends the small one.
        var small = DatasetGenerator.Enumerate(42, DatasetSize.Small).ToList();
        var large = DatasetGenerator.Enumerate(42, DatasetSize.Large).ToList();
        var firstHr = large.First(d => d.RelativePath == "hr-policies/hr-policies-0001.md");

        Assert.Equal(small.First(d => d.RelativePath == "hr-policies/hr-policies-001.md").Bytes, firstHr.Bytes);
    }

    private static void AssertSiloCount(string root, string silo, int expected)
    {
        var dir = Path.Combine(root, silo);
        Assert.True(Directory.Exists(dir), $"silo directory missing: {silo}");
        var count = Directory.GetFiles(dir, "*.md", SearchOption.TopDirectoryOnly).Length;
        Assert.Equal(expected, count);
    }

    private static List<string> BuildManifest(string root)
    {
        var lines = new List<string>();
        foreach (var file in Directory.GetFiles(root, "*.md", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            lines.Add($"{hash}  {rel}");
        }
        return lines;
    }
}
