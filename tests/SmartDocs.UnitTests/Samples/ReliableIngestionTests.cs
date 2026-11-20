using RagInDotNet.Samples.ReliableIngestion;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Registry;

namespace SmartDocs.UnitTests.Samples;

/// <summary>
/// The Chapter 5 and Chapter 25 sample: one lifecycle, two scopes. A document runs
/// prepare, validate, publish and collect against a durable file registry; whole
/// generations are built, published with a compare-and-swap, rolled back (erasures
/// re-applied first) and collected.
/// </summary>
public sealed class ReliableIngestionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reliable-ingestion-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_document_update_publishes_a_new_version_and_collect_waits_for_the_grace_period()
    {
        var facts = (await ReliableIngestionDemo.RunAsync(_dir)).Documents;

        Assert.StartsWith("sha-", facts.FirstVersion, StringComparison.Ordinal);
        Assert.NotEqual(facts.FirstVersion, facts.SecondVersion);
        Assert.Equal(PublicationState.Collected, facts.FirstVersionStateAfterCollect);
        Assert.Equal(0, facts.DeletedInsideGracePeriod);
        Assert.Equal(4, facts.DeletedAfterGracePeriod);
        Assert.Equal(2, facts.HandbookRowsAfterCollect);
    }

    [Fact]
    public async Task Unchanged_content_is_a_no_op_and_an_older_event_is_refused()
    {
        var facts = (await ReliableIngestionDemo.RunAsync(_dir)).Documents;

        Assert.True(facts.RepeatWasNoOp);
        Assert.True(facts.StaleEventRefused);
    }

    [Fact]
    public async Task The_registry_survives_a_restart_and_a_lock_free_reader_sees_what_the_writer_published()
    {
        var facts = (await ReliableIngestionDemo.RunAsync(_dir)).Documents;

        Assert.Equal(facts.SecondVersion, facts.RecordAfterRestart.PublishedVersion);
        Assert.Equal(3, facts.RecordAfterRestart.LastSourceSequence);
        Assert.Equal(facts.SecondVersion, facts.PublishedVersionSeenByReader);
        Assert.True(facts.SecondWriterRefused);
    }

    [Fact]
    public async Task A_stale_publisher_loses_the_compare_and_swap_and_the_pointer_does_not_move()
    {
        var facts = (await ReliableIngestionDemo.RunAsync(_dir)).Generations;

        Assert.True(facts.StalePublishRefused);
        Assert.Equal(facts.FirstGeneration, facts.ActiveAfterStalePublish);
        Assert.Equal(facts.SecondGeneration, facts.ActiveAfterPublish);
        Assert.Equal(IndexGenerationState.Retired, facts.FirstStateAfterPublish);
    }

    [Fact]
    public async Task Rollback_re_applies_the_erasure_before_the_retired_generation_serves_again()
    {
        var facts = (await ReliableIngestionDemo.RunAsync(_dir)).Generations;

        Assert.Equal(0, facts.ErasedRowsInActiveAfterErasure);
        Assert.True(facts.ErasedRowsInRetiredBeforeRollback > 0, "the retired generation still holds the erased rows before the rollback");
        Assert.Equal(0, facts.ErasedRowsAfterRollback);
        Assert.Equal(facts.FirstGeneration, facts.ActiveAfterRollback);
    }

    [Fact]
    public async Task Collect_refuses_the_active_generation_and_one_inside_retention_then_drops_the_index()
    {
        var facts = (await ReliableIngestionDemo.RunAsync(_dir)).Generations;

        Assert.True(facts.CollectOfActiveRefused);
        Assert.True(facts.CollectInsideRetentionRefused);
        Assert.Equal(IndexGenerationState.Collected, facts.SecondStateAfterCollect);
        Assert.True(facts.SecondIndexDropped);
    }

    [Fact]
    public async Task The_document_registry_on_disk_outlives_the_run()
    {
        var report = await ReliableIngestionDemo.RunAsync(_dir);

        await using var reader = await FileDocumentRegistryReader.OpenAsync(Path.Combine(_dir, "documents"));
        var records = await reader.ListAsync(report.Generations.FirstGeneration).ToListAsync();
        Assert.Contains(records, r => r.Key.DocumentId == "handbook" && r.PublishedVersion == report.Documents.SecondVersion);
        Assert.Contains(records, r => r.Key.DocumentId == "review-e123" && r.Tombstoned);
    }

    [Fact]
    public async Task A_directory_that_already_holds_state_is_refused()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, "keep.txt"), "x");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReliableIngestionDemo.RunAsync(_dir));
    }

    [Theory]
    [InlineData(ReliableIngestionDemo.Checkpoints.DocumentsPublished)]
    [InlineData(ReliableIngestionDemo.Checkpoints.WriterReopened)]
    public async Task A_failure_mid_run_releases_the_document_registry_lock(string failAt)
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ReliableIngestionDemo.RunAsync(_dir, Fail(failAt)));
        Assert.Equal("injected at " + failAt, ex.Message);

        // A new writer on the same folder succeeds only if the failed run released registry.lock.
        var reopen = await Record.ExceptionAsync(async () =>
        {
            await using var writer = await FileDocumentRegistry.OpenWriterAsync(Path.Combine(_dir, "documents"));
        });
        Assert.Null(reopen);
    }

    [Fact]
    public async Task The_program_deletes_its_temporary_folder_when_the_run_fails()
    {
        var tempRoot = Path.Combine(_dir, "temp-root");
        Directory.CreateDirectory(tempRoot);
        using var output = new StringWriter();
        using var error = new StringWriter();

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReliableIngestionProgram.RunAsync(
            [], output, error, tempRoot, Fail(ReliableIngestionDemo.Checkpoints.DocumentsPublished)));

        Assert.Empty(Directory.EnumerateFileSystemEntries(tempRoot));
    }

    [Fact]
    public async Task The_program_deletes_its_temporary_folder_after_a_successful_run()
    {
        var tempRoot = Path.Combine(_dir, "temp-root");
        Directory.CreateDirectory(tempRoot);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await ReliableIngestionProgram.RunAsync([], output, error, tempRoot);

        Assert.Equal(0, exit);
        Assert.Contains("== Part 2", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(tempRoot));
    }

    private static Action<string> Fail(string failAt) => step =>
    {
        if (step == failAt)
        {
            throw new InvalidOperationException("injected at " + failAt);
        }
    };

    [Fact]
    public async Task The_narrative_prints_each_step()
    {
        var report = await ReliableIngestionDemo.RunAsync(_dir);

        var text = string.Join('\n', report.Lines);
        foreach (var step in new[] { "prepare", "validate", "publish", "collect", "rollback", "erasure" })
        {
            Assert.Contains(step, text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
