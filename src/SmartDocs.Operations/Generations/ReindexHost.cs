using System.Globalization;
using SmartDocs.Core.Offline;

namespace SmartDocs.Operations.Generations;

/// <summary>
/// The options of <c>tools/SmartDocs.Reindex</c> that compose the tool rather than
/// parameterize one command: where the state lives, which backend and pointer it writes,
/// and which embedder a <c>build</c> uses. <see cref="TrySplit"/> takes them out of the
/// command line and leaves the rest to <see cref="ReindexCli"/>.
/// </summary>
public sealed record ReindexHostOptions
{
    /// <summary>The <c>--pointer</c> value of the file pointer in <c>{state}/generations</c>.</summary>
    public const string FilePointer = "file";

    /// <summary>The <c>--pointer</c> value of the backend's alias.</summary>
    public const string AliasPointer = "alias";

    /// <summary>The usage lines of the host options, printed after <see cref="ReindexCli.Usage"/>.</summary>
    public const string Usage = """
        host options (any command):
          --state <dir>        state folder (default ./.smartdocs-reindex)
          --qdrant <host:port> Qdrant gRPC endpoint, or --azure-search <https endpoint> (Azure AI Search)
          --alias <name>       logical index and alias name (default smartdocs); --tenant <id> (default default)
          --pointer file|alias the pointer publish moves (default: the backend's alias; file without a backend)
          --embedder offline|ollama|openai|azure-openai   (default offline: bag-of-words-256/256)
          --model <id> --dimensions <n> --endpoint <url>  the embedder of a build (default: the generation spec's model)
        """;

    /// <summary>The <c>--state</c> folder; <see langword="null"/> for <c>./.smartdocs-reindex</c>.</summary>
    public string? State { get; init; }

    /// <summary>The Qdrant gRPC endpoint (<c>host:port</c>), when the generations live in Qdrant.</summary>
    public string? Qdrant { get; init; }

    /// <summary>The Azure AI Search endpoint, when the generations live in Azure AI Search.</summary>
    public string? AzureSearch { get; init; }

    /// <summary>
    /// The pointer <c>publish</c> moves: <see cref="FilePointer"/> or <see cref="AliasPointer"/>;
    /// <see langword="null"/> for the backend's alias (or the file pointer without a backend).
    /// </summary>
    public string? PointerKind { get; init; }

    /// <summary>The logical index name; it must equal the API's <c>SmartDocs:Generations:Alias</c>.</summary>
    public string Alias { get; init; } = "smartdocs";

    /// <summary>The tenant stamped on the documents a directory source reads.</summary>
    public string Tenant { get; init; } = "default";

    /// <summary>The embedder kind, one of <see cref="ReindexEmbedders.Kinds"/>.</summary>
    public string Embedder { get; init; } = ReindexEmbedders.Offline;

    /// <summary>The embedding model (an Azure OpenAI deployment name); the generation spec's model when <see langword="null"/>.</summary>
    public string? Model { get; init; }

    /// <summary>The model's vector width; the generation spec's dimensions when <see langword="null"/>.</summary>
    public int? Dimensions { get; init; }

    /// <summary>The embedder's endpoint (Ollama, an OpenAI-compatible base address, or the Azure OpenAI resource).</summary>
    public string? Endpoint { get; init; }

    /// <summary>
    /// Split <paramref name="args"/> into the command line of <see cref="ReindexCli"/> and the
    /// host options. <c>--model</c> and <c>--dimensions</c> belong to <c>discover</c> (the
    /// spec) when they follow the <c>discover</c> verb, and to the embedder otherwise. The
    /// verb is the first argument that is neither a host option nor a host option's value,
    /// so host options may come before it.
    /// </summary>
    /// <param name="args">The process arguments.</param>
    /// <param name="cli">The arguments left for <see cref="ReindexCli"/>.</param>
    /// <param name="host">The host options.</param>
    /// <param name="error">Why the host options are invalid; <see langword="null"/> when they are valid.</param>
    /// <returns><see langword="true"/> when the host options are valid.</returns>
    public static bool TrySplit(IReadOnlyList<string> args, out List<string> cli, out ReindexHostOptions host, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        cli = [];
        host = new ReindexHostOptions();
        error = null;
        var verb = VerbIndex(args);
        var discover = verb < args.Count && args[verb] == "discover";
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            var isHostOption = IsHostOption(name) || (IsEmbedderModelOption(name) && !(discover && i > verb));
            if (!isHostOption)
            {
                cli.Add(name);
                continue;
            }
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                error = $"{name} needs a value.";
                return false;
            }
            var value = args[++i];
            switch (name)
            {
                case "--state": host = host with { State = value }; break;
                case "--qdrant": host = host with { Qdrant = value }; break;
                case "--azure-search": host = host with { AzureSearch = value }; break;
                case "--pointer": host = host with { PointerKind = value }; break;
                case "--alias": host = host with { Alias = value }; break;
                case "--tenant": host = host with { Tenant = value }; break;
                case "--embedder": host = host with { Embedder = value }; break;
                case "--endpoint": host = host with { Endpoint = value }; break;
                case "--model": host = host with { Model = value }; break;
                default:
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var dimensions) || dimensions <= 0)
                    {
                        error = $"--dimensions must be a positive integer, not '{value}'.";
                        return false;
                    }
                    host = host with { Dimensions = dimensions };
                    break;
            }
        }
        error = host.Validate();
        return error is null;
    }

    private static bool IsHostOption(string name) => name is
        "--state" or "--qdrant" or "--azure-search" or "--pointer" or "--alias" or "--tenant" or "--embedder" or "--endpoint";

    private static bool IsEmbedderModelOption(string name) => name is "--model" or "--dimensions";

    /// <summary>The index of the verb: the first argument that is not a host option or its value.</summary>
    private static int VerbIndex(IReadOnlyList<string> args)
    {
        var i = 0;
        while (i < args.Count && (IsHostOption(args[i]) || IsEmbedderModelOption(args[i])))
        {
            i += 2;
        }
        return i;
    }

    private string? Validate()
    {
        if (Qdrant is not null && AzureSearch is not null)
        {
            return "pass --qdrant or --azure-search, not both.";
        }
        if (Qdrant is { } qdrant && (qdrant.Split(':', 2) is var parts && (parts[0].Length == 0
            || (parts.Length == 2 && !(int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536)))))
        {
            return $"--qdrant must be host or host:port, not '{qdrant}'.";
        }
        if (AzureSearch is { } search
            && !(Uri.TryCreate(search, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
        {
            return $"--azure-search must be an absolute https endpoint (https://<service>.search.windows.net), not '{search}'.";
        }
        if (PointerKind is not null and not (FilePointer or AliasPointer))
        {
            return $"--pointer must be file or alias, not '{PointerKind}'.";
        }
        if (PointerKind == AliasPointer && Qdrant is null && AzureSearch is null)
        {
            return "--pointer alias needs --qdrant or --azure-search.";
        }
        if (!ReindexEmbedders.Kinds.Contains(Embedder, StringComparer.Ordinal))
        {
            return $"unknown embedder '{Embedder}': use one of {string.Join(", ", ReindexEmbedders.Kinds)}.";
        }
        if (Embedder == ReindexEmbedders.Offline
            && ((Model is not null && Model != HashingEmbeddingGenerator.ModelId)
                || (Dimensions is not null && Dimensions != HashingEmbeddingGenerator.Dimensions)))
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"the offline embedder is {HashingEmbeddingGenerator.ModelId}/{HashingEmbeddingGenerator.Dimensions}: pass --embedder ollama, openai or azure-openai to build with another model.");
        }
        return null;
    }
}
