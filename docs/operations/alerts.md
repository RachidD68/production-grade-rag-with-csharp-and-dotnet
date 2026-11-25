# Alert rules

> Written 2026-11-25 against `deploy/modules/alerts.bicep`. The rules compile with Bicep 0.49.2
> (`az bicep build`, `az bicep lint`) and appear in the offline `bicep snapshot` of
> `prod.bicepparam` and `staging.bicepparam` (`deploy/tests/Test-DeployGuards.ps1`). They have
> not been deployed to a subscription from this repository, and their queries have not run
> against a live workspace. Treat the thresholds as starting points to tune on your own traffic.

`deploy/main.bicep` deploys the rules when `enableAlerts = true` (the default; `dev.bicepparam`
turns it off). Each rule's description names its runbook, and each runbook names its rule and
threshold on its **Alert** line.

## The rules

`<env>` is the `environment` parameter (`staging`, `prod`).

| Rule | Signal | Default threshold | Severity, receivers | Runbook |
|---|---|---|---|---|
| `alert-smartdocs-<env>-error-rate` | `AppServiceHTTPLogs` of the production site, `CsUriStem` starting with `/api/ask` (both routes): share with `ScStatus >= 500` | > 2% over 5 min, at least 20 requests | Sev 1, page | [error-rate-high.md](../runbooks/error-rate-high.md) |
| `alert-smartdocs-<env>-latency-p95` | `AppServiceHTTPLogs` of the production site, `POST /api/ask` (non-streaming): `percentile(TimeTaken, 95)` in ms | > 3000 ms over 10 min, at least 20 requests | Sev 1, page | [p95-latency-high.md](../runbooks/p95-latency-high.md) |
| `alert-smartdocs-<env>-canary-errors` | `AppServiceHTTPLogs` of the `staging` slot, `/api/ask*`: share with `ScStatus >= 500` | > 2% over 5 min, at least 10 requests | Sev 3, page | [canary-rollback.md](../runbooks/canary-rollback.md) |
| `alert-smartdocs-<env>-cosmos-throttling` | Cosmos DB platform metric `TotalRequests`, dimension `StatusCode = 429` | > 50 in 5 min | Sev 2, page | [audit-log-lag.md](../runbooks/audit-log-lag.md) |
| `alert-smartdocs-<env>-reindex-failed` | `customEvents` named `smartdocs.reindex.run` with `outcome = failed` | any in the last hour | Sev 3, notify | [reindex-cutover.md](../runbooks/reindex-cutover.md#scheduled-runs) |
| `alert-smartdocs-<env>-reindex-missed` | `customEvents` named `smartdocs.reindex.run`, any outcome | none within `P2D` (two missed nightly runs) | Sev 3, notify | [reindex-cutover.md](../runbooks/reindex-cutover.md#scheduled-runs) |

The two reindex rules are created only when `enableScheduledReindex = true`.

Where the signals come from:

- **`AppServiceHTTPLogs`**: the App Service front end's request log. `appService.bicep` sends it,
  with `AppServiceConsoleLogs`, from the site and from the `staging` slot to the Log Analytics
  workspace of `appInsights.bicep` (diagnostic setting `smartdocs-logs`). It needs no code in the
  API. `TimeTaken` is the full request time, which for `/api/ask/stream` is the whole stream, so
  the latency rule reads the non-streaming route only. The log rules use `skipQueryValidation`,
  because the table appears only once the first request has been shipped.
- **Cosmos DB `TotalRequests`**: a platform metric, no code needed.
- **`smartdocs.reindex.run`**: `deploy/webjobs/smartdocs-reindex/run.sh` posts one event per
  scheduled run to the Application Insights ingestion endpoint of
  `APPLICATIONINSIGHTS_CONNECTION_STRING`, with `outcome` = `succeeded`, `failed` or `skipped`. It
  needs `curl` in the API container image. Without `curl` the run is not recorded, and the
  missed-run rule fires after two nights.

## Receivers

No address or URL is in the templates. The four receiver parameters are empty by default:

| Parameter | Used by | Shape |
|---|---|---|
| `alertPageEmailReceivers` | Sev 1-3 rules above marked "page" | `[{ name: 'oncall', emailAddress: '<address>' }]` |
| `alertPageWebhookReceivers` | same | `[{ name: 'oncall', serviceUri: '<on-call tool inbound URL>' }]` |
| `alertNotifyEmailReceivers` | the two reindex rules | as above |
| `alertNotifyWebhookReceivers` | the two reindex rules | as above |

A list left empty creates no action group: the rules still fire and show in Azure Monitor >
Alerts, but nobody is notified. Set at least the paging receivers in `prod.bicepparam` before you
rely on the runbooks. A webhook URL that embeds a key is a secret: read it with
`readEnvironmentVariable(...)` in the parameter file rather than committing it.

## Tuning

Override any threshold through `alertThresholds` in the parameter file; keys you leave out keep
their defaults:

```bicep
param alertThresholds = {
  errorRatePercent: 2            // error-rate-high
  latencyP95Ms: 3000             // p95-latency-high
  canaryErrorRatePercent: 2      // canary-rollback
  minRequestsPerWindow: 20       // floor for the production ratio and percentile
  minCanaryRequestsPerWindow: 10 // floor for the canary ratio
  cosmosThrottledRequests: 50    // audit-log-lag early warning
  reindexMissedWindow: 'P2D'     // reindex-missed look-back (ISO 8601)
}
```

How to pick the numbers:

1. **Measure before you tighten.** Run the rule's query over the last two weeks in Log Analytics
   (the query text is in the rule, or in `alerts.bicep`), bin it by the rule's window, and look
   at the distribution. A threshold below the normal p99 of the signal pages every day.
2. **Error rate.** 2% is the runbook's paging line. With little traffic a few failures cross it;
   raise `minRequestsPerWindow` rather than the percentage, so the rule waits for enough requests
   to judge.
3. **p95 latency.** 3000 ms is the runbook's SLO for the non-streaming answer. Set it from your
   own SLO and from `tools/SmartDocs.LoadTest` runs on your SKU; a larger embedding model or a
   reranker moves it.
4. **Canary.** Keep it at least as strict as the production error rate: the slot sees less traffic,
   so `minCanaryRequestsPerWindow` is lower. During a ramp, the smoke test in `deploy-prod.yml` is
   the first gate; this rule covers the minutes after it.
5. **Cosmos throttling.** Some 429s are normal at provisioned throughput. Read the 429 count per
   5 minutes over a busy week and set the threshold above it, or raise the container's RU/s.
6. **Reindex missed.** Keep the window longer than one schedule interval plus the longest run. With
   the nightly default (`0 0 2 * * *`), `P1D` fires at every run boundary; `P2D` fires after two
   missed nights.

Severity, frequency and window are fixed in `alerts.bicep`; edit the module to change them.

## Signals with no rule

These runbooks name a trigger that does not reach Azure Monitor in the deployed shape, so no rule reads it. The API emits the SmartDocs meters, but the API exports them only over OTLP (`AddSmartDocsTelemetryWithExport`, when `OTEL_EXPORTER_OTLP_ENDPOINT` is set) and no Azure Monitor exporter is pinned, so they reach Azure Monitor only through an OTLP collector the operator adds. Adding a
rule on a signal that never arrives would look like coverage and page nobody.

| Runbook trigger | Why there is no rule | What a rule would need |
|---|---|---|
| [faithfulness-degraded.md](../runbooks/faithfulness-degraded.md): rolling 7-day faithfulness < 0.82 | The API hosts the sampler behind `SmartDocs:Faithfulness:Sampling:Enabled` (off by default, `src/SmartDocs.Operations/Compliance/FaithfulnessSampling.cs`) and records `rag.faithfulness.sample` (meter `SmartDocs.Quality`), but the metric leaves the process only over OTLP. | Sampling enabled with a qualified judge, an OTLP collector (or a pinned Azure Monitor exporter), then a scheduled query rule on the 7-day mean. |
| [audit-log-lag.md](../runbooks/audit-log-lag.md): audit-log lag > 5 min | `AuditLogger` records `audit.writer.lag.seconds` (meter `SmartDocs.Audit`) after each write, but it leaves the process only over OTLP, and no audit Service Bus queue is deployed. The Cosmos throttling rule above is the early warning. | An OTLP collector (or a pinned Azure Monitor exporter), then a rule on the lag. |
| Cost or budget burn | `smartdocs.cost.usd` and `smartdocs.cost.unpriced_tokens` (meter `SmartDocs.Cost`) exist, and the API registers them, but they leave the process only over OTLP. No runbook covers cost. | An OTLP collector or exporter, then a rule on the counter; or an Azure Cost Management budget on the resource group. |
| Cache hit-rate collapse | `smartdocs.cache.lookups` (meter `SmartDocs.Cache`, tags `cache.layer`, `cache.outcome`) has the same gap. No runbook covers it. | An OTLP collector or exporter, then a ratio rule on `cache.outcome = hit`. |
| Ingestion backlog | `ingestWorker.bicep` scales on a Service Bus queue, but no Service Bus namespace is deployed by `main.bicep`. | The namespace in Bicep, then a metric rule on `ActiveMessages`. |
| [qdrant-restore.md](../runbooks/qdrant-restore.md) | The `qdrant` backend is dev-only; `dev.bicepparam` turns alerts off. | Not planned. |
| [graph-tenant-ids.md](../runbooks/graph-tenant-ids.md) | Its trigger is a migration condition, not a runtime signal. | Not applicable. |

The runbooks' `requests`, `dependencies`, `exceptions` and `customMetrics` queries read Application
Insights tables that fill only once the API exports telemetry to it. Until then, the
`AppServiceHTTPLogs` queries in each runbook are the ones that return rows.
