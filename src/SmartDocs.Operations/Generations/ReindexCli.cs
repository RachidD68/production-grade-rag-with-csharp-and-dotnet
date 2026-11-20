using System.Globalization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Generations;

namespace SmartDocs.Operations.Generations;

/// <summary>
/// Reference: the argument parsing, printed lines and exit codes of
/// <c>tools/SmartDocs.Reindex</c>, over <see cref="ReindexCommands"/>. The tool only
/// composes the registries, the pointer, the provisioner and the embedder.
/// </summary>
/// <remarks>
/// Exit codes: <c>0</c> done; <c>1</c> refused (an invalid transition, a lost
/// compare-and-swap, a failed validation, an unknown generation, retention not over);
/// <c>2</c> usage error; <c>3</c> partial build (a document was rejected or refused as
/// stale), unless <c>build --allow-partial</c> accepts it.
/// </remarks>
public static class ReindexCli
{
    /// <summary>The exit code of a build that rejected a document or refused one as stale.</summary>
    public const int PartialBuild = 3;

    private static readonly string[] Flags = ["allow-partial"];

    /// <summary>The usage text printed on a usage error.</summary>
    public const string Usage = """
        usage: smartdocs-reindex <command> [options]
          discover --model <id> --dimensions <n> [--distance cosine|dot|euclid] [--chunker recursive-<n>|sentence-<n>]
                   [--parser <name>/<version>] [--format <index-format>] [--reason <text>]
          build <generation-id> --source <path> [--allow-partial]
          validate <generation-id>
          publish <generation-id>
          rollback [<generation-id>]
          retire <generation-id>
          collect <generation-id>
          status
        """;

    /// <summary>Run one command; <c>build</c> reads its source with the chunker and parsers of the generation's spec.</summary>
    /// <param name="args">The command line, command first.</param>
    /// <param name="commands">The reindex verbs over the composed registries.</param>
    /// <param name="output">Receives the result lines.</param>
    /// <param name="error">Receives errors and the usage text.</param>
    /// <param name="sourceFor">
    /// Turns the <c>--source</c> value into a reader that the build hands the spec's chunker
    /// and parsers (for example <see cref="ReindexSources.FromDirectory(string, string, Core.Abstractions.IChunker, IReadOnlyList{ParserIdentity}, string?, string, CancellationToken)"/>).
    /// </param>
    /// <param name="defaultIndexFormat">The <c>--format</c> value when none is given (the backend's index format).</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The process exit code.</returns>
    public static Task<int> RunAsync(
        IReadOnlyList<string> args,
        ReindexCommands commands,
        TextWriter output,
        TextWriter error,
        Func<string, ReindexSourceReader> sourceFor,
        string defaultIndexFormat = "in-memory/brute-force/v1",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(sourceFor);
        return RunCoreAsync(args, commands, output, error,
            (id, source, ct) => commands.BuildAsync(id, sourceFor(source), ct), defaultIndexFormat, cancellationToken);
    }

    /// <summary>Run one command; <c>build</c> takes documents that are already chunked.</summary>
    /// <param name="args">The command line, command first.</param>
    /// <param name="commands">The reindex verbs over the composed registries.</param>
    /// <param name="output">Receives the result lines.</param>
    /// <param name="error">Receives errors and the usage text.</param>
    /// <param name="sourceFor">Turns the <c>--source</c> value into chunked source documents; it answers for matching the spec's chunker and parsers.</param>
    /// <param name="defaultIndexFormat">The <c>--format</c> value when none is given (the backend's index format).</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The process exit code.</returns>
    public static Task<int> RunAsync(
        IReadOnlyList<string> args,
        ReindexCommands commands,
        TextWriter output,
        TextWriter error,
        Func<string, IAsyncEnumerable<BackfillDocument>> sourceFor,
        string defaultIndexFormat = "in-memory/brute-force/v1",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(sourceFor);
        return RunCoreAsync(args, commands, output, error,
            (id, source, ct) => commands.BuildAsync(id, sourceFor(source), ct), defaultIndexFormat, cancellationToken);
    }

    private static async Task<int> RunCoreAsync(
        IReadOnlyList<string> args,
        ReindexCommands commands,
        TextWriter output,
        TextWriter error,
        Func<string, string, CancellationToken, Task<ReindexBuildResult>> build,
        string defaultIndexFormat,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (!TryParse(args, out var command, out var positional, out var options, out var flags))
        {
            return await UsageAsync(error).ConfigureAwait(false);
        }
        try
        {
            switch (command)
            {
                case "discover" when positional.Count == 0:
                    if (!TryBuildSpec(options, defaultIndexFormat, out var spec))
                    {
                        return await UsageAsync(error).ConfigureAwait(false);
                    }
                    if (UnknownChunker(spec.ChunkerId) is { } chunkerError)
                    {
                        // Refused here, before anything is registered, rather than at build.
                        await error.WriteLineAsync("error: " + chunkerError).ConfigureAwait(false);
                        return await UsageAsync(error).ConfigureAwait(false);
                    }
                    var discovered = await commands.DiscoverAsync(spec, cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync(
                        $"discovered {discovered.Id} ({discovered.PhysicalIndexName}) {spec.Embedding.ModelId}/{spec.Embedding.Dimensions} {spec.Embedding.Distance}, chunker {spec.ChunkerId}").ConfigureAwait(false);
                    return 0;

                case "build" when positional.Count == 1 && options.TryGetValue("source", out var source):
                    var built = await build(positional[0], source, cancellationToken).ConfigureAwait(false);
                    var b = built.Backfill;
                    await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                        $"built {built.Generation.Id} into {built.Generation.PhysicalIndexName}: {b.Published} published, {b.Unchanged} unchanged, {b.Rejected} rejected, {b.Stale} stale, {b.Skipped} skipped ({b.Total} documents)")).ConfigureAwait(false);
                    foreach (var problem in b.Problems)
                    {
                        await output.WriteLineAsync("  ! " + problem).ConfigureAwait(false);
                    }
                    if ((b.Rejected > 0 || b.Stale > 0) && !flags.Contains("allow-partial"))
                    {
                        await error.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                            $"error: {b.Rejected} rejected and {b.Stale} stale document(s): the build is partial. Fix the source and run build again, or pass --allow-partial to accept it.")).ConfigureAwait(false);
                        return PartialBuild;
                    }
                    return 0;

                case "validate" when positional.Count == 1:
                    var validated = await commands.ValidateAsync(positional[0], cancellationToken).ConfigureAwait(false);
                    await WriteValidationAsync(output, validated).ConfigureAwait(false);
                    return validated.State == IndexGenerationState.Ready ? 0 : 1;

                case "publish" when positional.Count == 1:
                    var published = await commands.PublishAsync(positional[0], cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync(
                        $"published {published.Id}: pointer -> {published.PhysicalIndexName} ({published.History[^1].Reason})").ConfigureAwait(false);
                    await output.WriteLineAsync("  pointer moved: " + commands.ActivePointerDescription).ConfigureAwait(false);
                    return 0;

                case "rollback" when positional.Count <= 1:
                    var restored = await commands.RollbackAsync(positional.Count == 1 ? positional[0] : null, cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync($"rolled back to {restored.Id}: pointer -> {restored.PhysicalIndexName} ({restored.History[^1].Reason})").ConfigureAwait(false);
                    return 0;

                case "retire" when positional.Count == 1:
                    var retired = await commands.RetireAsync(positional[0], cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync($"retired {retired.Id}").ConfigureAwait(false);
                    return 0;

                case "collect" when positional.Count == 1:
                    var collected = await commands.CollectAsync(positional[0], cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync($"collected {collected.Id}: index {collected.PhysicalIndexName} dropped").ConfigureAwait(false);
                    return 0;

                case "status" when positional.Count == 0:
                    foreach (var line in (await commands.StatusAsync(cancellationToken).ConfigureAwait(false)).Describe())
                    {
                        await output.WriteLineAsync(line).ConfigureAwait(false);
                    }
                    return 0;

                default:
                    return await UsageAsync(error).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            // InvalidGenerationTransitionException, PublishConflictException and
            // GenerationConcurrencyException are InvalidOperationExceptions too.
            await error.WriteLineAsync("error: " + ex.Message).ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task WriteValidationAsync(TextWriter output, IndexGeneration validated)
    {
        var report = validated.Validation;
        var counts = report is null
            ? string.Empty
            : string.Create(CultureInfo.InvariantCulture, $" (docs={report.DocumentCount} chunks={report.ChunkCount}")
              + (report.Metrics.TryGetValue(RetrievalEvaluationGate.RecallMetric, out var recall)
                  ? string.Create(CultureInfo.InvariantCulture, $" recall@{report.Metrics.GetValueOrDefault(RetrievalEvaluationGate.KMetric):0}={recall:0.000}")
                  : string.Empty)
              + ")";
        await output.WriteLineAsync($"validated {validated.Id}: {validated.State}{counts}").ConfigureAwait(false);
        foreach (var problem in report?.Problems ?? [])
        {
            await output.WriteLineAsync("  ! " + problem).ConfigureAwait(false);
        }
    }

    private static bool TryBuildSpec(Dictionary<string, string> options, string defaultIndexFormat, out IndexGenerationSpec spec)
    {
        spec = null!;
        if (!options.TryGetValue("model", out var model)
            || !options.TryGetValue("dimensions", out var dimensionsText)
            || !int.TryParse(dimensionsText, NumberStyles.None, CultureInfo.InvariantCulture, out var dimensions)
            || dimensions <= 0)
        {
            return false;
        }
        var distance = options.GetValueOrDefault("distance", "cosine");
        if (distance is not ("cosine" or "dot" or "euclid"))
        {
            return false;
        }
        var parserText = options.GetValueOrDefault("parser", "plain-text/1.0");
        var slash = parserText.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == parserText.Length - 1)
        {
            return false;
        }
        spec = new IndexGenerationSpec(
            new EmbeddingProfile(model, dimensions, distance),
            options.GetValueOrDefault("chunker", "recursive-800"),
            [new ParserIdentity(parserText[..slash], parserText[(slash + 1)..])],
            options.GetValueOrDefault("format", defaultIndexFormat),
            options.GetValueOrDefault("reason"));
        return true;
    }

    /// <summary>Why <paramref name="chunkerId"/> is not an id <see cref="ReindexChunkers"/> knows; <see langword="null"/> when it is one.</summary>
    private static string? UnknownChunker(string chunkerId)
    {
        try
        {
            _ = ReindexChunkers.Resolve(chunkerId);
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return ex.Message;
        }
    }

    private static bool TryParse(
        IReadOnlyList<string> args, out string command, out List<string> positional, out Dictionary<string, string> options, out HashSet<string> flags)
    {
        command = args.Count > 0 ? args[0] : string.Empty;
        positional = [];
        options = new Dictionary<string, string>(StringComparer.Ordinal);
        flags = new HashSet<string>(StringComparer.Ordinal);
        if (command.Length == 0 || command.StartsWith('-'))
        {
            return false;
        }
        for (var i = 1; i < args.Count; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal) && Flags.Contains(args[i][2..]))
            {
                flags.Add(args[i][2..]);
            }
            else if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return false;
                }
                options[args[i][2..]] = args[++i];
            }
            else
            {
                positional.Add(args[i]);
            }
        }
        return true;
    }

    private static async Task<int> UsageAsync(TextWriter error)
    {
        await error.WriteLineAsync(Usage + Environment.NewLine + ReindexHostOptions.Usage).ConfigureAwait(false);
        return 2;
    }
}
