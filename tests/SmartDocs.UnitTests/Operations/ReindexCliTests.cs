using Azure;
using Azure.Search.Documents.Indexes;
using Microsoft.Extensions.AI;
using Qdrant.Client;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Ingestion.Chunking;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Operations;
using SmartDocs.Operations.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.UnitTests.Generations;
using SmartDocs.UnitTests.VectorStores;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// <c>tools/SmartDocs.Reindex</c> is a thin command line over <see cref="ReindexCommands"/>;
/// the parsing, the printed lines and the exit codes live in <see cref="ReindexCli"/>.
/// </summary>
public sealed class ReindexCliTests
{
    private static async Task<(int Exit, string Out, string Err)> RunAsync(ReindexHarness harness, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await ReindexCli.RunAsync(args, harness.Commands, output, error,
            source => source == "corpus" ? ReindexFixtures.Source(ReindexFixtures.Corpus) : ReindexFixtures.Source(ReindexFixtures.Corpus[..1]));
        return (exit, output.ToString().ReplaceLineEndings("\n"), error.ToString().ReplaceLineEndings("\n"));
    }

    private static async Task<string> DiscoverAsync(ReindexHarness harness)
    {
        var (exit, output, _) = await RunAsync(harness, "discover", "--model", "bag-of-words-256", "--dimensions", "256", "--reason", "first build");
        Assert.Equal(0, exit);
        return output.Split(' ')[1];
    }

    [Fact]
    public async Task The_whole_runbook_runs_through_the_command_line()
    {
        var harness = new ReindexHarness();

        var id = await DiscoverAsync(harness);
        var build = await RunAsync(harness, "build", id, "--source", "corpus");
        var validate = await RunAsync(harness, "validate", id);
        var publish = await RunAsync(harness, "publish", id);
        var status = await RunAsync(harness, "status");

        Assert.Equal("g-20261119-001", id);
        Assert.Equal((0, $"built {id} into docs__{id}: 4 published, 0 unchanged, 0 rejected, 0 stale, 0 skipped (4 documents)\n"), (build.Exit, build.Out));
        Assert.Equal((0, $"validated {id}: Ready (docs=4 chunks=4)\n"), (validate.Exit, validate.Out));
        Assert.Equal(0, publish.Exit);
        Assert.Equal($"published {id}: pointer -> docs__{id} (published; erasures re-applied: 0 document(s); after erasure: 4 document(s), 4 chunk(s))\n  pointer moved: in-memory\n", publish.Out);
        Assert.StartsWith($"active: {id} -> docs__{id} (pointer revision 1)\n* {id}  Published", status.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discover_builds_the_spec_from_its_options()
    {
        var harness = new ReindexHarness();

        var (exit, output, _) = await RunAsync(harness, "discover", "--model", "bag-of-words-256", "--dimensions", "256",
            "--distance", "dot", "--chunker", "recursive-400", "--parser", "markdown-frontmatter/2.0.0", "--format", "qdrant/hnsw-m16-ef128/v1", "--reason", "smaller chunks");

        Assert.Equal(0, exit);
        Assert.Equal("discovered g-20261119-001 (docs__g-20261119-001) bag-of-words-256/256 dot, chunker recursive-400\n", output);
        var spec = (await harness.Generations.GetAsync("g-20261119-001"))!.Spec;
        Assert.Equal("qdrant/hnsw-m16-ef128/v1", spec.IndexFormatVersion);
        Assert.Equal("smaller chunks", spec.Reason);
        Assert.Equal(new SmartDocs.Core.Documents.ParserIdentity("markdown-frontmatter", "2.0.0"), Assert.Single(spec.Parsers));
    }

    [Fact]
    public async Task A_failed_validation_exits_1_and_prints_each_problem()
    {
        var harness = new ReindexHarness(options: new GenerationLifecycleOptions { MinChunkCount = 2 });
        var id = await DiscoverAsync(harness);
        await RunAsync(harness, "build", id, "--source", "one-document");

        var (exit, output, _) = await RunAsync(harness, "validate", id);

        Assert.Equal(1, exit);
        Assert.Equal($"validated {id}: Failed (docs=1 chunks=1)\n  ! chunk count 1 is below the minimum 2\n", output);
    }

    [Fact]
    public async Task A_refused_command_exits_1_with_the_reason_on_stderr()
    {
        var harness = new ReindexHarness();
        var id = await DiscoverAsync(harness);

        var (exit, output, error) = await RunAsync(harness, "publish", id);

        Assert.Equal(1, exit);
        Assert.Empty(output);
        Assert.Equal($"error: Generation '{id}' cannot move from Discovered to Published.\n", error);
    }

    [Fact]
    public async Task Discover_refuses_an_unknown_chunker_and_registers_nothing()
    {
        var harness = new ReindexHarness();

        var (exit, output, error) = await RunAsync(harness, "discover", "--model", "bag-of-words-256", "--dimensions", "256", "--chunker", "bogus");

        Assert.Equal(2, exit);
        Assert.Empty(output);
        Assert.StartsWith("error: Unknown chunker id 'bogus'. Known ids: recursive-", error, StringComparison.Ordinal);
        Assert.Empty((await harness.Commands.StatusAsync()).Generations);
    }

    [Theory]
    [InlineData()]
    [InlineData("frobnicate")]
    [InlineData("build")]
    [InlineData("build", "g-1")]
    [InlineData("discover", "--model", "m")]
    [InlineData("discover", "--model", "m", "--dimensions", "many")]
    public async Task A_usage_error_exits_2_and_prints_the_usage(params string[] args)
    {
        var harness = new ReindexHarness();

        var (exit, _, error) = await RunAsync(harness, args);

        Assert.Equal(2, exit);
        Assert.Contains("usage: smartdocs-reindex", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rollback_retire_and_collect_print_one_line_each()
    {
        var harness = new ReindexHarness(options: new GenerationLifecycleOptions { RetentionPeriod = TimeSpan.Zero });
        var g1 = await harness.PublishedAsync();
        var g2 = await harness.PublishedAsync();
        var g3 = await harness.Commands.DiscoverAsync(ReindexFixtures.Spec);
        await harness.Commands.BuildAsync(g3.Id, ReindexFixtures.Source(ReindexFixtures.Corpus));
        await harness.Commands.ValidateAsync(g3.Id);

        var rollback = await RunAsync(harness, "rollback");
        var retire = await RunAsync(harness, "retire", g3.Id);
        var collect = await RunAsync(harness, "collect", g2.Id);

        Assert.Equal(
            (0, $"rolled back to {g1.Id}: pointer -> docs__{g1.Id} (rolled back; erasures re-applied: 0 document(s); after erasure: 4 document(s), 4 chunk(s))\n"),
            (rollback.Exit, rollback.Out));
        Assert.Equal((0, $"retired {g3.Id}\n"), (retire.Exit, retire.Out));
        Assert.Equal((0, $"collected {g2.Id}: index docs__{g2.Id} dropped\n"), (collect.Exit, collect.Out));
    }

    [Fact]
    public async Task The_directory_source_reads_each_text_file_as_one_revised_document()
    {
        using var dir = new TempFolder();
        await File.WriteAllTextAsync(dir.File("vacation.md"), "Employees accrue twenty paid vacation days per fiscal year.");
        await File.WriteAllTextAsync(dir.File("remote.txt"), "Remote work is allowed up to three days per week.");
        await File.WriteAllTextAsync(dir.File("ignored.json"), "{}");
        var parser = new SmartDocs.Core.Documents.ParserIdentity("plain-text", "1.0");

        List<BackfillDocument> documents = [];
        await foreach (var document in ReindexSources.FromDirectory(dir.Path, "tenant-a", new RecursiveCharacterChunker(), parser))
        {
            documents.Add(document);
        }

        Assert.Equal(["remote", "vacation"], documents.Select(d => d.Revision.DocumentId));
        var remote = documents[0];
        Assert.Equal("tenant-a", remote.Revision.TenantId);
        Assert.Equal(parser, remote.Revision.Parser);
        Assert.Equal(File.GetLastWriteTimeUtc(dir.File("remote.txt")).Ticks, remote.Revision.SourceSequence);
        Assert.StartsWith("sha-", remote.Revision.Version, StringComparison.Ordinal);
        Assert.Equal("remote#0", Assert.Single(remote.Chunks).ChunkId);
    }

    [Fact]
    public async Task Build_hands_the_source_reader_the_chunker_and_parsers_of_the_spec()
    {
        var harness = new ReindexHarness();
        var discover = await RunAsync(harness, "discover", "--model", "bag-of-words-256", "--dimensions", "256",
            "--chunker", "recursive-400", "--parser", "markdown-frontmatter/2.0.0");
        var id = discover.Out.Split(' ')[1];
        IChunker? usedChunker = null;
        IReadOnlyList<ParserIdentity>? usedParsers = null;
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await ReindexCli.RunAsync(["build", id, "--source", "corpus"], harness.Commands, output, error,
            source => (chunker, parsers) =>
            {
                (usedChunker, usedParsers) = (chunker, parsers);
                return ReindexFixtures.Source(ReindexFixtures.Corpus);
            });

        Assert.Equal(0, exit);
        Assert.Equal(400, Assert.IsType<RecursiveCharacterChunker>(usedChunker).MaxChunkSize);
        Assert.Equal([new ParserIdentity("markdown-frontmatter", "2.0.0")], usedParsers);
    }

    [Fact]
    public async Task The_directory_source_stamps_each_file_with_the_first_spec_parser_that_reads_its_extension()
    {
        using var dir = new TempFolder();
        await File.WriteAllTextAsync(dir.File("vacation.md"), "Employees accrue twenty paid vacation days per fiscal year.");
        await File.WriteAllTextAsync(dir.File("remote.txt"), "Remote work is allowed up to three days per week.");
        ParserIdentity markdown = new("markdown-frontmatter", "2.0.0"), plain = new("plain-text", "1.0");

        List<BackfillDocument> documents = [];
        await foreach (var document in ReindexSources.FromDirectory(dir.Path, "tenant-a", new RecursiveCharacterChunker(), [markdown, plain]))
        {
            documents.Add(document);
        }

        Assert.Equal([("remote", plain), ("vacation", markdown)], documents.Select(d => (d.Revision.DocumentId, d.Revision.Parser)));
    }

    [Fact]
    public async Task The_directory_source_reads_only_the_extensions_its_parsers_accept_and_refuses_an_unknown_parser()
    {
        using var dir = new TempFolder();
        await File.WriteAllTextAsync(dir.File("vacation.md"), "Employees accrue twenty paid vacation days per fiscal year.");
        await File.WriteAllTextAsync(dir.File("remote.txt"), "Remote work is allowed up to three days per week.");

        List<string> markdownOnly = [];
        await foreach (var document in ReindexSources.FromDirectory(dir.Path, "t", new RecursiveCharacterChunker(), [new ParserIdentity("markdown", "1.0")]))
        {
            markdownOnly.Add(document.Revision.DocumentId);
        }
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in ReindexSources.FromDirectory(dir.Path, "t", new RecursiveCharacterChunker(), [new ParserIdentity("pdf", "1.0")]))
            {
            }
        });

        Assert.Equal(["vacation"], markdownOnly);
        Assert.Contains("'pdf'", ex.Message, StringComparison.Ordinal);
    }

    private static async IAsyncEnumerable<BackfillDocument> NewerThenOlder()
    {
        await Task.Yield();
        yield return ReindexFixtures.Document("default", "doc-00", "Employees accrue twenty paid vacation days per fiscal year.", sequence: 2);
        yield return ReindexFixtures.Document("default", "doc-00", "Employees accrue ten paid vacation days per fiscal year.", sequence: 1);
        var good = ReindexFixtures.Document("default", "doc-01", "Remote work is allowed up to three days per week with approval.");
        yield return good with { Chunks = [good.Chunks[0] with { DocumentId = "someone-else" }] };
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    public async Task A_build_that_rejects_or_refuses_a_stale_document_exits_3_unless_partial_is_allowed(bool allowPartial, int expectedExit)
    {
        var harness = new ReindexHarness();
        var id = await DiscoverAsync(harness);
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] args = allowPartial ? ["build", id, "--source", "mixed", "--allow-partial"] : ["build", id, "--source", "mixed"];

        var exit = await ReindexCli.RunAsync(args, harness.Commands, output, error, _ => NewerThenOlder());

        Assert.Equal(expectedExit, exit);
        Assert.StartsWith($"built {id} into docs__{id}: 1 published, 0 unchanged, 1 rejected, 1 stale, 0 skipped (3 documents)\n", output.ToString().ReplaceLineEndings("\n"), StringComparison.Ordinal);
        if (allowPartial)
        {
            Assert.Empty(error.ToString());
        }
        else
        {
            Assert.Equal("error: 1 rejected and 1 stale document(s): the build is partial. Fix the source and run build again, or pass --allow-partial to accept it.\n",
                error.ToString().ReplaceLineEndings("\n"));
        }
    }

    [Fact]
    public async Task The_state_folder_holds_the_document_registry_in_registry_where_the_api_reads_it()
    {
        using var dir = new TempFolder();

        await using (var state = await ReindexState.OpenAsync(dir.Path, "smartdocs"))
        {
            Assert.Equal(Path.Combine(dir.Path, "generations"), state.Layout.Generations);
            Assert.Equal(Path.Combine(dir.Path, "registry"), state.Layout.Registry);
            Assert.Equal(Path.Combine(dir.Path, "erasures"), state.Layout.Erasures);
        }

        Assert.Equal(["erasures", "generations", "registry"],
            Directory.EnumerateDirectories(dir.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        await using var reader = await SmartDocs.Ingestion.Registry.FileDocumentRegistryReader.OpenAsync(Path.Combine(dir.Path, "registry"));
    }

    [Fact]
    public async Task A_legacy_documents_folder_is_refused_with_the_move_to_make()
    {
        using var dir = new TempFolder();
        Directory.CreateDirectory(dir.File("documents"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ReindexState.OpenAsync(dir.Path, "smartdocs"));

        Assert.Equal(
            $"'{dir.File("documents")}' is the document registry of an earlier smartdocs-reindex. The API reads the registry from " +
            $"'{dir.File("registry")}' (SmartDocs:Registry:Directory): move the folder there, then run the command again.",
            ex.Message);
        Assert.False(Directory.Exists(dir.File("registry")));
        Assert.False(Directory.Exists(dir.File("generations")));
    }

    private static readonly Dictionary<string, string> Keys = new(StringComparer.Ordinal)
    {
        ["OPENAI_API_KEY"] = "sk-test-only",
        ["AZURE_OPENAI_API_KEY"] = "azure-test-only",
    };

    private static string? Environment(string name) => Keys.GetValueOrDefault(name);

    [Fact]
    public void Host_options_leave_the_command_its_own_options_and_take_the_embedder_ones()
    {
        var ok = ReindexHostOptions.TrySplit(
            ["build", "g-1", "--source", "./docs", "--embedder", "ollama", "--model", "nomic-embed-text", "--dimensions", "768",
             "--endpoint", "http://ollama.internal:11434", "--state", "st", "--allow-partial"],
            out var cli, out var host, out var error);

        Assert.True(ok, error);
        Assert.Equal(["build", "g-1", "--source", "./docs", "--allow-partial"], cli);
        Assert.Equal(new ReindexHostOptions { State = "st", Embedder = "ollama", Model = "nomic-embed-text", Dimensions = 768, Endpoint = "http://ollama.internal:11434" }, host);
    }

    [Fact]
    public void Discover_keeps_model_and_dimensions_for_the_spec_and_the_embedder_defaults_to_offline()
    {
        var ok = ReindexHostOptions.TrySplit(["discover", "--model", "text-embedding-3-large", "--dimensions", "3072"], out var cli, out var host, out var error);

        Assert.True(ok, error);
        Assert.Equal(["discover", "--model", "text-embedding-3-large", "--dimensions", "3072"], cli);
        Assert.Equal(ReindexEmbedders.Offline, host.Embedder);
        Assert.Null(host.Model);
    }

    [Fact]
    public void Host_options_before_discover_leave_model_and_dimensions_for_the_spec()
    {
        var ok = ReindexHostOptions.TrySplit(
            ["--state", "./s", "--qdrant", "h:6334", "discover", "--model", "m", "--dimensions", "256"], out var cli, out var host, out var error);

        Assert.True(ok, error);
        Assert.Equal(["discover", "--model", "m", "--dimensions", "256"], cli);
        Assert.Equal(new ReindexHostOptions { State = "./s", Qdrant = "h:6334" }, host);
    }

    [Fact]
    public void Model_and_dimensions_before_another_verb_stay_embedder_options()
    {
        var ok = ReindexHostOptions.TrySplit(
            ["--embedder", "ollama", "--model", "nomic-embed-text", "--dimensions", "768", "build", "g-1", "--source", "./docs"], out var cli, out var host, out var error);

        Assert.True(ok, error);
        Assert.Equal(["build", "g-1", "--source", "./docs"], cli);
        Assert.Equal(("nomic-embed-text", 768), (host.Model, host.Dimensions));
    }

    [Theory]
    [InlineData("unknown embedder 'word2vec'", "build", "g-1", "--embedder", "word2vec")]
    [InlineData("--dimensions must be a positive integer", "build", "g-1", "--embedder", "openai", "--dimensions", "many")]
    [InlineData("the offline embedder is bag-of-words-256/256", "build", "g-1", "--model", "text-embedding-3-large")]
    public void Bad_embedder_options_are_a_usage_error(string expected, params string[] args)
    {
        Assert.False(ReindexHostOptions.TrySplit(args, out _, out _, out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ollama", null, "ollama", "http://localhost:11434/")]
    [InlineData("openai", null, "openai", "https://api.openai.com/v1")]
    [InlineData("azure-openai", "https://my-aoai.openai.azure.com", "openai", "https://my-aoai.openai.azure.com/openai/v1/")]
    public async Task The_embedder_kind_selects_the_provider_client_and_the_model_of_the_spec(string kind, string? endpoint, string provider, string providerUri)
    {
        var harness = new ReindexHarness();
        var generation = await harness.Commands.DiscoverAsync(ReindexFixtures.Spec with { Embedding = new EmbeddingProfile("text-embedding-3-large", 3072, "cosine") });
        var host = new ReindexHostOptions { Embedder = kind, Endpoint = endpoint };

        var embedder = ReindexEmbedders.For(host, Environment)(generation);
        using var generator = ReindexEmbedders.CreateGenerator(host, "text-embedding-3-large", Environment);

        Assert.Equal(("text-embedding-3-large", 3072), (embedder.EmbeddingModel, embedder.Dimensions));
        var metadata = generator.GetService<EmbeddingGeneratorMetadata>();
        Assert.NotNull(metadata);
        Assert.Equal(provider, metadata.ProviderName);
        Assert.Equal(new Uri(providerUri), metadata.ProviderUri);
        Assert.Equal("text-embedding-3-large", metadata.DefaultModelId);
    }

    [Fact]
    public async Task The_offline_embedder_is_the_default_and_is_refused_for_a_spec_of_another_model()
    {
        var harness = new ReindexHarness();
        var offline = new ReindexHostOptions();
        var spec = ReindexFixtures.Spec with { Embedding = new EmbeddingProfile("text-embedding-3-large", 3072, "cosine") };
        var generation = await harness.Commands.DiscoverAsync(spec);
        var commands = new ReindexCommands(harness.Lifecycle, harness.Generations, harness.Pointer, harness.Provisioner, harness.Documents,
            ReindexEmbedders.For(offline, Environment), time: harness.Time);

        using var generator = ReindexEmbedders.CreateGenerator(offline, HashingEmbeddingGenerator.ModelId, Environment);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => commands.BuildAsync(generation.Id, ReindexFixtures.Source(ReindexFixtures.Corpus)));

        Assert.IsType<HashingEmbeddingGenerator>(generator);
        Assert.EndsWith("but the embedder is bag-of-words-256/256.", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_embedder_model_other_than_the_spec_is_refused_before_the_index_is_created()
    {
        var harness = new ReindexHarness();
        var generation = await harness.Commands.DiscoverAsync(ReindexFixtures.Spec with { Embedding = new EmbeddingProfile("text-embedding-3-large", 3072, "cosine") });
        var host = new ReindexHostOptions { Embedder = "openai", Model = "text-embedding-3-small", Dimensions = 1536 };
        var commands = new ReindexCommands(harness.Lifecycle, harness.Generations, harness.Pointer, harness.Provisioner, harness.Documents,
            ReindexEmbedders.For(host, Environment), time: harness.Time);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => commands.BuildAsync(generation.Id, ReindexFixtures.Source(ReindexFixtures.Corpus)));

        Assert.Equal($"Generation '{generation.Id}' is specified for text-embedding-3-large/3072, but the embedder is text-embedding-3-small/1536.", ex.Message);
        Assert.Throws<InvalidOperationException>(() => harness.Provisioner.Open(generation));
    }

    [Theory]
    [InlineData("openai", "OPENAI_API_KEY")]
    [InlineData("azure-openai", "AZURE_OPENAI_API_KEY")]
    public void A_hosted_embedder_without_its_key_is_refused_with_the_variable_to_set(string kind, string variable)
    {
        var host = new ReindexHostOptions { Embedder = kind, Endpoint = "https://my-aoai.openai.azure.com" };

        var ex = Assert.Throws<InvalidOperationException>(() => ReindexEmbedders.CreateGenerator(host, "text-embedding-3-large", _ => null));

        Assert.Contains(variable, ex.Message, StringComparison.Ordinal);
    }

    private sealed class RecordingClients
    {
        public List<string> Calls { get; } = [];

        public ReindexClients Clients => new(
            (host, port) =>
            {
                Calls.Add($"qdrant {host}:{port}");
                return new QdrantClient(host, port);   // never called: the client connects lazily
            },
            endpoint =>
            {
                Calls.Add($"azure-search {endpoint}");
                return new SearchIndexClient(endpoint, new AzureKeyCredential("test-only"));   // never called either
            });
    }

    private static ReindexHostOptions Host(params string[] args)
    {
        Assert.True(ReindexHostOptions.TrySplit(args, out _, out var host, out var error), error);
        return host;
    }

    [Fact]
    public void Azure_search_selects_the_generation_index_provisioner_and_the_alias_pointer()
    {
        using var dir = new TempFolder();
        var fake = new RecordingClients();

        using var backend = ReindexBackend.Select(
            Host("publish", "g-1", "--azure-search", "https://search-smartdocs.search.windows.net", "--alias", "smartdocs"),
            ReindexStateLayout.Of(dir.Path), fake.Clients);

        Assert.Equal(["azure-search https://search-smartdocs.search.windows.net/"], fake.Calls);
        Assert.Equal("smartdocs", Assert.IsType<AzureSearchAliasGenerationPointer>(backend.ActivePointer).AliasName);
        Assert.IsType<AzureSearchGenerationIndexProvisioner>(backend.Provisioner);
        Assert.Equal(("azure-search/hnsw/v1", true), (backend.IndexFormat, backend.HasIndex));
    }

    [Fact]
    public void Qdrant_selects_the_collection_provisioner_and_the_alias_pointer()
    {
        using var dir = new TempFolder();
        var fake = new RecordingClients();

        using var backend = ReindexBackend.Select(Host("publish", "g-1", "--qdrant", "qdrant.internal:6400", "--alias", "docs"), ReindexStateLayout.Of(dir.Path), fake.Clients);

        Assert.Equal(["qdrant qdrant.internal:6400"], fake.Calls);
        Assert.Equal("docs", Assert.IsType<QdrantAliasGenerationPointer>(backend.ActivePointer).AliasName);
        Assert.IsType<QdrantGenerationIndexProvisioner>(backend.Provisioner);
        // The default layout is the hybrid one the Qdrant hybrid retriever queries (named dense + sparse).
        Assert.Equal((QdrantGenerationIndexProvisioner.HybridIndexFormat, true), (backend.IndexFormat, backend.HasIndex));
    }

    [Fact]
    public void Qdrant_layout_dense_keeps_the_single_vector_format()
    {
        using var dir = new TempFolder();

        using var backend = ReindexBackend.Select(Host("publish", "g-1", "--qdrant", "localhost:6334", "--qdrant-layout", "dense"),
            ReindexStateLayout.Of(dir.Path), new RecordingClients().Clients);

        Assert.Equal(QdrantGenerationIndexProvisioner.DenseIndexFormat, backend.IndexFormat);
    }

    [Fact]
    public async Task A_qdrant_build_creates_the_hybrid_collection_the_hybrid_retriever_queries()
    {
        using var dir = new TempFolder();
        var fake = new QdrantFakeGrpc()
            .WithAliases()
            .WithCollectionExists(_ => false)
            .On("Collections/Create", _ => QdrantFakeGrpc.Ok())
            .On("Points/CreateFieldIndex", _ => QdrantFakeGrpc.Completed());
        using var backend = ReindexBackend.Select(Host("discover", "--qdrant", "localhost:6334"),
            ReindexStateLayout.Of(dir.Path), new ReindexClients((_, _) => fake.Client, _ => throw new InvalidOperationException("not used")));
        var spec = ReindexFixtures.Spec with { IndexFormatVersion = backend.IndexFormat };
        var generation = new IndexGeneration("g-20261125-001", IndexGenerationState.Preparing, "smartdocs__g-20261125-001", spec, 1, DateTimeOffset.UnixEpoch, []);

        var store = await backend.Provisioner.CreateAsync(generation);

        var create = Assert.Single(fake.Requests<Qdrant.Client.Grpc.CreateCollection>("Collections/Create"));
        Assert.Equal("dense", Assert.Single(create.VectorsConfig.ParamsMap.Map).Key);
        Assert.Equal("sparse", Assert.Single(create.SparseVectorsConfig.Map).Key);
        Assert.NotNull(Assert.IsType<QdrantVectorStore>(store).HybridVectors);
    }

    [Fact]
    public void Postgres_selects_the_table_provisioner_and_the_pointer_row_named_after_the_alias()
    {
        using var dir = new TempFolder();
        var connections = new List<string>();
        var clients = new RecordingClients().Clients with
        {
            Postgres = connection =>
            {
                connections.Add(connection);
                return Npgsql.NpgsqlDataSource.Create(connection);   // never opened: Select does not connect
            },
        };

        using var backend = ReindexBackend.Select(
            Host("publish", "g-1", "--postgres", "Host=db.internal;Database=smartdocs", "--alias", "docs"), ReindexStateLayout.Of(dir.Path), clients);

        Assert.Equal(["Host=db.internal;Database=smartdocs"], connections);
        var pointer = Assert.IsType<PostgresGenerationPointer>(backend.ActivePointer);
        Assert.Equal(("docs", "postgres-row"), (pointer.Name, pointer.Kind));
        Assert.IsType<PostgresGenerationIndexProvisioner>(backend.Provisioner);
        Assert.Equal((PostgresGenerationIndexProvisioner.IndexFormat, true), (backend.IndexFormat, backend.HasIndex));
    }

    [Fact]
    public void Postgres_with_pointer_file_keeps_the_file_pointer()
    {
        using var dir = new TempFolder();

        using var backend = ReindexBackend.Select(
            Host("publish", "g-1", "--postgres", "Host=localhost", "--pointer", "file"), ReindexStateLayout.Of(dir.Path), new RecordingClients().Clients);

        Assert.IsType<FileActiveGenerationPointer>(backend.ActivePointer);
        Assert.IsType<PostgresGenerationIndexProvisioner>(backend.Provisioner);
    }

    [Fact]
    public void A_postgres_connection_string_can_come_from_the_environment()
    {
        Assert.Equal("Host=localhost", ReindexBackend.ResolveConnectionString("Host=localhost"));
        Assert.Equal("Host=pg", ReindexBackend.ResolveConnectionString("env:SD_PG", name => name == "SD_PG" ? "Host=pg" : null));
        var missing = Assert.Throws<InvalidOperationException>(() => ReindexBackend.ResolveConnectionString("env:SD_PG", _ => null));
        Assert.Contains("SD_PG is not set", missing.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pass --qdrant or --azure-search, not both", "status", "--qdrant", "localhost:6334", "--azure-search", "https://s.search.windows.net")]
    [InlineData("--azure-search must be an absolute https endpoint", "status", "--azure-search", "search-smartdocs")]
    [InlineData("--pointer must be file or alias", "status", "--pointer", "postgres")]
    [InlineData("--pointer alias needs --qdrant or --azure-search", "status", "--pointer", "alias")]
    [InlineData("--qdrant-layout must be hybrid or dense", "status", "--qdrant", "localhost:6334", "--qdrant-layout", "sparse")]
    [InlineData("--qdrant-layout needs --qdrant", "status", "--qdrant-layout", "dense")]
    [InlineData("pass one backend: --qdrant, --azure-search or --postgres", "status", "--qdrant", "localhost:6334", "--postgres", "Host=localhost")]
    [InlineData("--postgres needs a connection string or env:VARIABLE", "status", "--postgres", "env:")]
    public void Bad_backend_options_are_a_usage_error(string expected, params string[] args)
    {
        Assert.False(ReindexHostOptions.TrySplit(args, out _, out _, out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_backend_publish_moves_the_file_pointer_that_the_api_reads()
    {
        using var dir = new TempFolder();
        var fake = new RecordingClients();
        using var backend = ReindexBackend.Select(Host("publish", "g-1"), ReindexStateLayout.Of(dir.Path), fake.Clients);
        Assert.IsType<FileActiveGenerationPointer>(backend.ActivePointer);
        Assert.Equal(("none", false), (backend.IndexFormat, backend.HasIndex));
        Assert.Empty(fake.Calls);

        // The tool refuses an index command without a backend, so an in-memory index stands in for one.
        var harness = new ReindexHarness();
        var provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));
        var lifecycle = new IndexGenerationLifecycle(harness.Generations, backend.ActivePointer, provisioner, harness.Erasures, harness.Documents, time: harness.Time);
        var commands = new ReindexCommands(lifecycle, harness.Generations, backend.ActivePointer, provisioner, harness.Documents, _ => ReindexFixtures.Embedder(), time: harness.Time);
        var generation = await commands.DiscoverAsync(ReindexFixtures.Spec);
        await commands.BuildAsync(generation.Id, ReindexFixtures.Source(ReindexFixtures.Corpus));
        await commands.ValidateAsync(generation.Id);
        await commands.PublishAsync(generation.Id);

        // CompositionRegistration: PointerKinds.File => new FileActiveGenerationPointer(SmartDocs:Generations:Directory).
        var api = new FileActiveGenerationPointer(Path.Combine(dir.Path, "generations"));
        Assert.Equal((generation.Id, generation.PhysicalIndexName), ((await api.ReadAsync())!.Value.GenerationId, (await api.ReadAsync())!.Value.PhysicalIndexName));
    }

    [Fact]
    public void Pointer_file_keeps_the_file_pointer_beside_a_qdrant_index_as_the_local_reference_reads_it()
    {
        using var dir = new TempFolder();
        var fake = new RecordingClients();

        using var backend = ReindexBackend.Select(Host("publish", "g-1", "--qdrant", "localhost:6334", "--pointer", "file"), ReindexStateLayout.Of(dir.Path), fake.Clients);

        Assert.IsType<FileActiveGenerationPointer>(backend.ActivePointer);
        Assert.IsType<QdrantGenerationIndexProvisioner>(backend.Provisioner);
        Assert.True(Directory.Exists(Path.Combine(dir.Path, "generations")));
    }

    [Fact]
    public async Task Publish_prints_the_file_pointer_folder_it_moved()
    {
        using var dir = new TempFolder();
        var layout = ReindexStateLayout.Of(dir.Path);
        using var backend = ReindexBackend.Select(Host("publish", "g-1"), layout, new RecordingClients().Clients);
        var harness = new ReindexHarness();
        var provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));
        var lifecycle = new IndexGenerationLifecycle(harness.Generations, backend.ActivePointer, provisioner, harness.Erasures, harness.Documents, time: harness.Time);
        var commands = new ReindexCommands(lifecycle, harness.Generations, backend.ActivePointer, provisioner, harness.Documents, _ => ReindexFixtures.Embedder(),
            new ReindexOptions { FilePointerDirectory = layout.Generations }, harness.Time);
        var generation = await commands.DiscoverAsync(ReindexFixtures.Spec);
        await commands.BuildAsync(generation.Id, ReindexFixtures.Source(ReindexFixtures.Corpus));
        await commands.ValidateAsync(generation.Id);

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await ReindexCli.RunAsync(["publish", generation.Id], commands, output, error, _ => ReindexFixtures.Source(ReindexFixtures.Corpus));

        Assert.Equal(0, exit);
        Assert.EndsWith($"\n  pointer moved: file {layout.Generations}\n", output.ToString().ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void An_alias_pointer_is_described_by_its_alias_name_and_kind()
    {
        using var dir = new TempFolder();
        using var backend = ReindexBackend.Select(
            Host("publish", "g-1", "--qdrant", "localhost:6334", "--alias", "docs"), ReindexStateLayout.Of(dir.Path), new RecordingClients().Clients);
        var harness = new ReindexHarness();
        var lifecycle = new IndexGenerationLifecycle(harness.Generations, backend.ActivePointer, backend.Provisioner, harness.Erasures, harness.Documents, time: harness.Time);

        var commands = new ReindexCommands(lifecycle, harness.Generations, backend.ActivePointer, backend.Provisioner, harness.Documents, _ => ReindexFixtures.Embedder(),
            new ReindexOptions { FilePointerDirectory = "ignored-for-an-alias" }, harness.Time);

        Assert.Equal("alias docs (qdrant-alias)", commands.ActivePointerDescription);
    }
}
