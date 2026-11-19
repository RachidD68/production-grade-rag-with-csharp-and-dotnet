using RagInDotNet.Samples.ContextualRetrievalDemo;

if (args is ["--write-data", var repositoryRoot])
{
    var manifest = LadderCorpusTemplate.WriteAll(LadderPaths.InRepository(repositoryRoot), DateOnly.FromDateTime(DateTime.UtcNow));
    Console.WriteLine($"Wrote {manifest.CaseCount} cases; corpus {manifest.CorpusFingerprint}.");
    return 0;
}

var data = LadderDataSet.Load(LadderPaths.NextToApp());
Console.WriteLine($"{data.Documents.Count} documents, {data.Cases.Count} cases.");
return 0;
