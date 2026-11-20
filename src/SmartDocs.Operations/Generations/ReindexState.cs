using SmartDocs.Ingestion.Generations;
using SmartDocs.Ingestion.Persistence;
using SmartDocs.Ingestion.Registry;

namespace SmartDocs.Operations.Generations;

/// <summary>
/// The folders of the reindex tool's <c>--state</c> directory. They match the API's
/// settings one for one, so the API reads exactly what the tool writes:
/// <list type="table">
///   <item><term><see cref="Generations"/></term><description><c>{state}/generations</c>: the generation registry, and the <c>file</c> pointer (<c>pointer.json</c>). The API's <c>SmartDocs:Generations:Directory</c>.</description></item>
///   <item><term><see cref="Registry"/></term><description><c>{state}/registry</c>: the document registry. The API's <c>SmartDocs:Registry:Directory</c>.</description></item>
///   <item><term><see cref="Erasures"/></term><description><c>{state}/erasures</c>: the erasure log.</description></item>
/// </list>
/// </summary>
/// <param name="Root">The <c>--state</c> directory, as a full path.</param>
public sealed record ReindexStateLayout(string Root)
{
    /// <summary>The folder of the first-edition-era layout that this tool no longer writes.</summary>
    public const string LegacyDocumentsFolder = "documents";

    /// <summary>The generation registry and the <c>file</c> pointer.</summary>
    public string Generations => Path.Combine(Root, "generations");

    /// <summary>The document registry.</summary>
    public string Registry => Path.Combine(Root, "registry");

    /// <summary>The erasure log.</summary>
    public string Erasures => Path.Combine(Root, "erasures");

    /// <summary>The layout of <paramref name="root"/>, refusing a state directory written by an earlier tool.</summary>
    /// <exception cref="InvalidOperationException">The directory holds a legacy <c>documents</c> folder.</exception>
    public static ReindexStateLayout Of(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var layout = new ReindexStateLayout(Path.GetFullPath(root));
        var legacy = Path.Combine(layout.Root, LegacyDocumentsFolder);
        if (Directory.Exists(legacy))
        {
            throw new InvalidOperationException(
                $"'{legacy}' is the document registry of an earlier smartdocs-reindex. The API reads the registry from " +
                $"'{layout.Registry}' (SmartDocs:Registry:Directory): move the folder there, then run the command again.");
        }
        return layout;
    }
}

/// <summary>
/// The durable state of the reindex tool, opened as the single writer: the generation
/// registry, the document registry and the erasure log, laid out by <see cref="ReindexStateLayout"/>.
/// </summary>
public sealed class ReindexState : IAsyncDisposable
{
    private ReindexState(
        ReindexStateLayout layout, FileIndexGenerationRegistry generations, FileDocumentRegistry documents, FileErasureTombstoneLog erasures)
    {
        Layout = layout;
        Generations = generations;
        Documents = documents;
        Erasures = erasures;
    }

    /// <summary>Where each part lives.</summary>
    public ReindexStateLayout Layout { get; }

    /// <summary>The generation registry (writer).</summary>
    public FileIndexGenerationRegistry Generations { get; }

    /// <summary>The document registry (writer).</summary>
    public FileDocumentRegistry Documents { get; }

    /// <summary>The erasure log.</summary>
    public FileErasureTombstoneLog Erasures { get; }

    /// <summary>Open the three journals under <paramref name="root"/> as their single writer.</summary>
    /// <param name="root">The <c>--state</c> directory.</param>
    /// <param name="alias">The logical index name; physical names are <c>{alias}__{id}</c>.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <exception cref="InvalidOperationException">The directory holds a legacy <c>documents</c> folder (nothing is created).</exception>
    public static async Task<ReindexState> OpenAsync(string root, string alias, CancellationToken cancellationToken = default)
    {
        var layout = ReindexStateLayout.Of(root);
        FileIndexGenerationRegistry? generations = null;
        FileDocumentRegistry? documents = null;
        try
        {
            generations = await FileIndexGenerationRegistry.OpenWriterAsync(layout.Generations, alias, cancellationToken: cancellationToken).ConfigureAwait(false);
            documents = await FileDocumentRegistry.OpenWriterAsync(layout.Registry, cancellationToken: cancellationToken).ConfigureAwait(false);
            var erasures = await FileErasureTombstoneLog.OpenAsync(layout.Erasures, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new ReindexState(layout, generations, documents, erasures);
        }
        catch
        {
            if (documents is not null)
            {
                await documents.DisposeAsync().ConfigureAwait(false);
            }
            if (generations is not null)
            {
                await generations.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Erasures.DisposeAsync().ConfigureAwait(false);
        await Documents.DisposeAsync().ConfigureAwait(false);
        await Generations.DisposeAsync().ConfigureAwait(false);
    }
}
