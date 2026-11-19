using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SmartDocs.UnitTests.Samples;

/// <summary>
/// <c>docs/sample-map.json</c> is the list the book's Appendix F generator reads:
/// one entry per companion sample, with its topic name, its path, the slug of the
/// chapter that owns it and a short label. These tests keep the map and the
/// <c>samples/</c> folder in step: every sample has one entry, every entry points at
/// a project whose folder, file, assembly and root namespace carry the topic name,
/// and no folder keeps a first-edition chapter prefix.
/// </summary>
public sealed partial class SampleMapTests
{
    private const string FourAgentLabel = "4-agent linear workflow (Researcher → Analyst → FactChecker → Writer)";

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RAG-in-DotNet.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("RAG-in-DotNet.slnx not found above the test output.");
    }

    // The version-pair lab is built outside the solution, once per pin, by the
    // FailureLabs tests; its project keeps the VersionPairLab name those tests use.
    private const string VersionPairTopic = "FailureLabs.VersionPair";

    private sealed record Entry(string Topic, string Path, string Project, string ChapterSlug, string Label);

    private static List<Entry> Map()
    {
        var file = Path.Combine(RepoRoot(), "docs", "sample-map.json");
        Assert.True(File.Exists(file), "docs/sample-map.json is missing.");
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        return doc.RootElement.GetProperty("samples").EnumerateArray()
            .Select(e => new Entry(
                e.GetProperty("topic").GetString()!,
                e.GetProperty("path").GetString()!,
                e.GetProperty("project").GetString()!,
                e.GetProperty("chapterSlug").GetString()!,
                e.GetProperty("label").GetString()!))
            .ToList();
    }

    private static IEnumerable<string> SampleFolders() =>
        Directory.EnumerateDirectories(Path.Combine(RepoRoot(), "samples"))
            .Where(d => Directory.EnumerateFiles(d, "*.csproj").Any())
            .Select(d => new DirectoryInfo(d).Name);

    [GeneratedRegex(@"^Ch\d\d_")]
    private static partial Regex ChapterPrefix();

    [Fact]
    public void No_sample_folder_keeps_a_chapter_prefix()
    {
        Assert.DoesNotContain(SampleFolders(), name => ChapterPrefix().IsMatch(name));
    }

    [Fact]
    public void The_map_lists_every_sample_folder_once()
    {
        var map = Map();

        Assert.Equal(map.Count, map.Select(e => e.Topic).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            SampleFolders().Order(StringComparer.Ordinal),
            map.Select(e => e.Topic).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Each_entry_points_at_a_project_named_after_its_topic()
    {
        foreach (var entry in Map())
        {
            Assert.Equal("samples/" + entry.Topic, entry.Path);
            Assert.False(string.IsNullOrWhiteSpace(entry.ChapterSlug), entry.Topic);
            Assert.False(string.IsNullOrWhiteSpace(entry.Label), entry.Topic);

            var name = entry.Topic == VersionPairTopic ? "VersionPairLab" : entry.Topic;
            Assert.Equal($"{entry.Path}/{name}.csproj", entry.Project);
            var csproj = Path.Combine(RepoRoot(), entry.Project);
            Assert.True(File.Exists(csproj), $"{entry.Project} is missing.");

            var props = XDocument.Load(csproj).Descendants("PropertyGroup").Elements().ToList();
            var assembly = props.FirstOrDefault(p => p.Name.LocalName == "AssemblyName")?.Value;
            Assert.True(assembly is null || assembly == name, $"{entry.Topic}: AssemblyName is {assembly}.");
            var rootNamespace = props.FirstOrDefault(p => p.Name.LocalName == "RootNamespace")?.Value;
            var lastSegment = entry.Topic.Split('.')[^1];
            Assert.True(
                rootNamespace is null || rootNamespace.EndsWith("." + lastSegment, StringComparison.Ordinal),
                $"{entry.Topic}: RootNamespace is {rootNamespace}.");
        }
    }

    [Fact]
    public void The_multi_agent_sample_is_labelled_as_the_four_agent_workflow()
    {
        var entry = Assert.Single(Map(), e => e.Topic == "MultiAgentOrchestration");

        Assert.Equal("agents", entry.ChapterSlug);
        Assert.Equal(FourAgentLabel, entry.Label);
    }
}
