using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using SmartDocs.Api.Composition;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// The files a LocalReference or AzureReference host reads, in a temporary folder: the
/// document registry and generation registry folders (written by the reindex job in
/// production), and a revocable <c>entitlements.json</c>. It also builds complete settings
/// for both profiles, issues test JWTs for LocalReference, and can publish the demo corpus
/// into a first generation the way the reindex job does.
/// </summary>
internal sealed class CompositionFixture : IDisposable
{
    public const string Tenant = "contoso";
    public const string Alice = "alice";
    public const string Audience = "smartdocs-api";
    public const string Issuer = "smartdocs-local-reference-tests";
    public const string SigningKey = "local-reference-test-signing-key-0123456789";

    /// <summary>The client id (a GUID) an Entra ID v2.0 token carries as its <c>aud</c>.</summary>
    public const string ClientId = "11111111-2222-3333-4444-555555555555";

    public CompositionFixture()
    {
        Root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "smartdocs-compositions", Guid.NewGuid().ToString("N"))).FullName;
        RegistryDirectory = Directory.CreateDirectory(Path.Combine(Root, "registry")).FullName;
        GenerationsDirectory = Directory.CreateDirectory(Path.Combine(Root, "generations")).FullName;
        EntitlementsFile = Path.Combine(Root, "entitlements.json");
        File.WriteAllText(EntitlementsFile,
            $$"""{ "{{Tenant}}": { "{{Alice}}": { "clearance": "Internal", "groups": [] } } }""");
    }

    public string Root { get; }

    public string RegistryDirectory { get; }

    public string GenerationsDirectory { get; }

    public string EntitlementsFile { get; }

    /// <summary>The store the published generation lives in (attach it with <see cref="UsePublishedStore"/>).</summary>
    public InMemoryGenerationIndexProvisioner Provisioner { get; } = new(name => new InMemoryVectorStore(name));

    /// <summary>A complete LocalReference configuration (Ollama, Qdrant, file registries, file entitlements, HS256 JWT).</summary>
    public Dictionary<string, string?> Local() => new()
    {
        ["SmartDocs:Composition"] = "LocalReference",
        ["SmartDocs:Llm:Provider"] = "Ollama",
        ["SmartDocs:Llm:Endpoint"] = "http://llm.test/",
        ["SmartDocs:Llm:ChatModel"] = "llama3.2",
        ["SmartDocs:Llm:EmbeddingModel"] = "nomic-embed-text",
        ["SmartDocs:Retrieval:Backend"] = "qdrant",
        ["SmartDocs:Retrieval:VectorSize"] = "64",
        ["SmartDocs:Retrieval:Qdrant:Host"] = "qdrant.test",
        ["SmartDocs:Retrieval:Qdrant:Collection"] = "smartdocs-chunks",
        ["SmartDocs:Registry:Directory"] = RegistryDirectory,
        ["SmartDocs:Generations:Directory"] = GenerationsDirectory,
        ["SmartDocs:Authorization:EntitlementsFile"] = EntitlementsFile,
        ["SmartDocs:Authentication:Audience"] = Audience,
        ["SmartDocs:Authentication:SigningKey"] = SigningKey,
        ["SmartDocs:Authentication:Issuer"] = Issuer,
    };

    /// <summary>A complete AzureReference configuration (Azure OpenAI, Azure AI Search, Redis, Entra ID JWT).</summary>
    public Dictionary<string, string?> Azure() => new()
    {
        ["SmartDocs:Composition"] = "AzureReference",
        ["SmartDocs:Llm:Provider"] = "AzureOpenAI",
        ["SmartDocs:Llm:Endpoint"] = "https://aoai.example.openai.azure.com/",
        ["SmartDocs:Llm:ApiKey"] = "test-key",
        ["SmartDocs:Llm:ChatModel"] = "gpt-5.6-terra",
        ["SmartDocs:Llm:EmbeddingModel"] = "text-embedding-3-small",
        ["SmartDocs:Retrieval:Backend"] = "azure-search",
        ["SmartDocs:Retrieval:VectorSize"] = "1536",
        ["SmartDocs:Retrieval:AzureSearch:Endpoint"] = "https://srch.example.search.windows.net",
        ["SmartDocs:Retrieval:AzureSearch:IndexName"] = "smartdocs-chunks",
        ["SmartDocs:Registry:Directory"] = RegistryDirectory,
        ["SmartDocs:Generations:Directory"] = GenerationsDirectory,
        ["SmartDocs:Cache:Redis:Host"] = "127.0.0.1:9",
        ["SmartDocs:Authentication:Authority"] = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000001/v2.0",
        ["SmartDocs:Authentication:Audience"] = "api://smartdocs",
    };

    /// <summary>An HS256 token for LocalReference, signed with <see cref="SigningKey"/>.</summary>
    public static string Token(string tenant, string subject, string audience = Audience) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Audience = audience,
            Issuer = Issuer,
            Subject = new ClaimsIdentity([new Claim("tid", tenant), new Claim("sub", subject)]),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256),
        });

    /// <summary>Replace the composed provisioner with <see cref="Provisioner"/> (no Qdrant server in the tests).</summary>
    public void UsePublishedStore(IServiceCollection services) =>
        services.AddSingleton<IGenerationIndexProvisioner>(Provisioner);

    /// <summary>
    /// Do what the reindex job does: discover a generation, publish every demo document into
    /// it as <see cref="Tenant"/> through the durable registries, validate, and move the file
    /// pointer with a compare-and-swap. The writers are closed afterwards; the API only reads.
    /// </summary>
    public async Task<IndexGeneration> PublishDemoCorpusAsync()
    {
        var generator = new HashingEmbeddingGenerator();
        var embedder = new EmbeddingService(generator, "nomic-embed-text", 64, NullLogger<EmbeddingService>.Instance);
        await using var generations = await FileIndexGenerationRegistry.OpenWriterAsync(GenerationsDirectory, alias: "smartdocs-chunks");
        await using var documents = await FileDocumentRegistry.OpenWriterAsync(RegistryDirectory);
        var lifecycle = new IndexGenerationLifecycle(
            generations, new FileActiveGenerationPointer(GenerationsDirectory), Provisioner, new InMemoryErasureTombstoneLog(), documents);

        var parser = new ParserIdentity("test-corpus", "1.0.0");
        var generation = await lifecycle.DiscoverAsync(new IndexGenerationSpec(
            new EmbeddingProfile("nomic-embed-text", 64, "cosine"), "one-chunk", [parser], "in-memory/brute-force/v1"));
        var (_, store) = await lifecycle.BeginPreparingAsync(generation.Id);
        var publication = new DocumentPublicationService(embedder, store, documents, generation.Id);
        foreach (var chunk in DemoCorpus.BuildChunks())
        {
            var sha = ContentHash.Sha256Hex(chunk.Text);
            var level = chunk.Metadata.ConfidentialityLevel;
            var revision = new DocumentRevision(
                Tenant, chunk.DocumentId, 1, RevisionFingerprint.VersionOf(sha, parser, Tenant, null, level),
                sha, $"corpus/{chunk.DocumentId}.md", parser, null, level, DateTimeOffset.UnixEpoch);
            var prepared = await publication.PrepareAsync(revision, [chunk]);
            Assert.True((await publication.ValidateAsync(prepared)).IsValid);
            await publication.PublishAsync(prepared);
        }
        await lifecycle.ValidateAsync(generation.Id);
        return await lifecycle.PublishAsync(generation.Id, expectedActive: null);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // best effort: a reader handle still closing must not fail the test
        }
        catch (UnauthorizedAccessException)
        {
            // best effort, as above
        }
    }
}
