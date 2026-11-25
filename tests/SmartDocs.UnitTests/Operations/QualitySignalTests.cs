using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SmartDocs.Core.Documents;
using SmartDocs.Generation;
using SmartDocs.Generation.Citations;
using SmartDocs.Generation.Observability;
using SmartDocs.Operations.Compliance;
using SmartDocs.Performance.Observability;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// The two signals the alert rules for faithfulness and audit lag need: the audit writer
/// records <c>audit.writer.lag.seconds</c>, the production sampler records
/// <c>rag.faithfulness.sample</c>, and the API hosts the sampler behind configuration.
/// Measurements are matched by their value, because other tests record on the same meters.
/// </summary>
public sealed class QualitySignalTests
{
    [Fact]
    public async Task The_audit_writer_records_its_lag_from_the_row_timestamp_to_the_end_of_the_write()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 25, 9, 0, 0, TimeSpan.Zero));
        using var lags = Listen(AuditMetrics.MeterName, AuditMetrics.WriterLagName);
        var logger = new AuditLogger(_ =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(2_437));   // a slow sink
            return Task.CompletedTask;
        }, clock);

        await logger.LogAsync("How many vacation days?", [], "Twenty.", [], faithfulnessScore: 1.0);

        Assert.Contains(2.437, lags.Values);
    }

    [Fact]
    public async Task Every_judged_sample_is_recorded_and_a_threshold_crossing_is_counted()
    {
        using var samples = Listen(FaithfulnessMetrics.MeterName, FaithfulnessMetrics.SampleName);
        using var alerts = Listen(FaithfulnessMetrics.MeterName, FaithfulnessMetrics.AlertsName);
        var sink = new RecordingSink();
        var sampler = new ProductionFaithfulnessSampler(new FixedJudge(0.4173), sink,
            new FaithfulnessSamplerOptions(SampleRate: 1.0, Threshold: 0.82), nextSampleRoll: () => 0.0);

        await sampler.OfferAsync(Answer("q-1"));

        Assert.Contains(0.4173, samples.Values);
        Assert.Single(sink.Alerts);
        Assert.NotEmpty(alerts.Values);
    }

    [Fact]
    public async Task The_sampling_pipeline_queues_answered_responses_and_the_hosted_service_judges_them()
    {
        var inbox = new FaithfulnessSamplingInbox(capacity: 8);
        var pipeline = new FaithfulnessSamplingPipeline(new FixedPipeline(), inbox);
        var sampler = new ProductionFaithfulnessSampler(new FixedJudge(0.9), new RecordingSink(),
            new FaithfulnessSamplerOptions(SampleRate: 1.0), nextSampleRoll: () => 0.0);
        using var service = new FaithfulnessSamplingService(inbox, sampler);

        var response = await pipeline.AskAsync("How many vacation days?");
        await foreach (var _ in pipeline.AskStreamingAsync("How many vacation days?"))
        {
        }
        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sampler.Samples.Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        await service.StopAsync(CancellationToken.None);

        Assert.Equal("Twenty days.", response.Answer);   // the response is unchanged
        Assert.Equal(2, sampler.Samples.Count);
        Assert.All(sampler.Samples, s => Assert.Equal(0.9, s.Score));
    }

    [Fact]
    public void A_full_inbox_drops_the_answer_instead_of_blocking_the_request()
    {
        var inbox = new FaithfulnessSamplingInbox(capacity: 1);

        Assert.True(inbox.TryOffer(Answer("q-1")));
        Assert.False(inbox.TryOffer(Answer("q-2")));
        Assert.Equal(1, inbox.Dropped);
    }

    [Fact]
    public void Sampling_is_registered_only_when_enabled_and_its_settings_are_checked()
    {
        var off = new ServiceCollection();
        Assert.False(off.AddFaithfulnessSampling(Configuration()));
        Assert.DoesNotContain(off, d => d.ServiceType == typeof(IHostedService));

        var on = new ServiceCollection();
        Assert.True(on.AddFaithfulnessSampling(Configuration(("Enabled", "true"), ("SampleRate", "0.02"), ("Threshold", "0.8"))));
        Assert.Contains(on, d => d.ServiceType == typeof(IHostedService));
        on.AddSingleton<IFaithfulnessJudge>(new FixedJudge(1));
        using var provider = on.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<ProductionFaithfulnessSampler>());

        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddFaithfulnessSampling(
            Configuration(("Enabled", "true"), ("SampleRate", "2"))));
    }

    [Fact]
    public void Telemetry_registers_every_smartdocs_meter_and_exports_only_with_an_endpoint()
    {
        Assert.Equal(["SmartDocs.Cost", "SmartDocs.Cache", "SmartDocs.Audit", "SmartDocs.Quality"], SmartDocsTelemetry.MeterNames);

        Assert.False(new ServiceCollection().AddSmartDocsTelemetryWithExport(new ConfigurationBuilder().Build()));
        Assert.True(new ServiceCollection().AddSmartDocsTelemetryWithExport(new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317")]).Build()));
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>($"{FaithfulnessSamplingRegistration.SectionName}:{s.Key}", s.Value)))
            .Build();

    private static ProductionAnswer Answer(string id) =>
        new(id, "How many vacation days?", "Twenty days.", [Source()]);

    private static RetrievalResult Source()
    {
        var metadata = new DocumentMetadata("hr-1", "hr", "HR", "Paris", "Internal", "Policy", 2026, "a", new DateOnly(2026, 1, 1), "Leave");
        return new RetrievalResult(new DocumentChunk("hr-1#0", "hr-1", 0, "Employees get twenty days.", 0, 26, metadata), 0.9);
    }

    private static Recorder Listen(string meter, string instrument) => new(meter, instrument);

    private sealed class Recorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<double> _values = [];
        private readonly Lock _gate = new();

        public Recorder(string meter, string instrument)
        {
            _listener.InstrumentPublished = (i, l) =>
            {
                if (i.Meter.Name == meter && i.Name == instrument)
                {
                    l.EnableMeasurementEvents(i);
                }
            };
            _listener.SetMeasurementEventCallback<double>((_, v, _, _) => { lock (_gate) { _values.Add(Math.Round(v, 6)); } });
            _listener.SetMeasurementEventCallback<long>((_, v, _, _) => { lock (_gate) { _values.Add(v); } });
            _listener.Start();
        }

        public IReadOnlyList<double> Values
        {
            get
            {
                lock (_gate)
                {
                    return [.. _values];
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class FixedJudge(double score) : IFaithfulnessJudge
    {
        public Task<double> ScoreAsync(ProductionAnswer answer, CancellationToken cancellationToken = default) => Task.FromResult(score);
    }

    private sealed class RecordingSink : IFaithfulnessAlertSink
    {
        public List<FaithfulnessAlert> Alerts { get; } = [];

        public Task AlertAsync(FaithfulnessAlert alert, CancellationToken cancellationToken = default)
        {
            Alerts.Add(alert);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedPipeline : IRagPipeline
    {
        public Task<RagResponse> AskAsync(string question, CancellationToken ct = default) =>
            Task.FromResult(new RagResponse("Twenty days.", [Source()], 1, "dense"));

        public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(string question, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new RagStreamEvent(RagStreamEventKind.Sources, Sources: [Source()]);
            yield return new RagStreamEvent(RagStreamEventKind.Token, Token: "Twenty ");
            yield return new RagStreamEvent(RagStreamEventKind.Token, Token: "days.");
            yield return new RagStreamEvent(RagStreamEventKind.Done);
        }
    }
}
