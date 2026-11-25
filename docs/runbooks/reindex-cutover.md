# Runbook: reindex cutover (index generations)

**Alert:** `alert-smartdocs-<env>-reindex-failed` (Sev 3, notify): a scheduled run reported `outcome = failed` in the last hour; `alert-smartdocs-<env>-reindex-missed` (Sev 3, notify): no scheduled run reported within `P2D`. Both read the `smartdocs.reindex.run` events of [Scheduled runs](#scheduled-runs); thresholds and tuning in [alerts.md](../operations/alerts.md). The cutover itself is planned and operator-driven: run it when a change needs every stored vector rebuilt (a new embedding model or dimension, a new chunker, a new parser version or a new index format).

Vectors from two embedding models cannot share one index, and an index built with one chunker cannot answer for another. So a rebuild is never done in place. It becomes a new **index generation**: its own physical index, built beside the live one, validated, then published by moving the active pointer with a compare-and-swap. The previous generation stays, retired, until its retention period ends, and that is the rollback. Each request resolves the pointer once, when it starts, and reads only that physical index until it finishes, so a cutover never mixes two generations in one answer.

The tool is `tools/SmartDocs.Reindex` (assembly `smartdocs-reindex`). It is the **only writer** of the generation registry, the document registry and the erasure log: file journals with a single-writer lock. The API and MCP hosts read them next to it.

## The command line

```text
smartdocs-reindex <command> [options]   [--state <dir>] [--qdrant host:port | --azure-search <https endpoint>] [--pointer file|alias]
                                        [--alias <name>] [--tenant <id>]
                                        [--embedder offline|ollama|openai|azure-openai] [--model <id>] [--dimensions <n>] [--endpoint <url>]
  discover --model <id> --dimensions <n> [--distance cosine|dot|euclid] [--chunker <id>]
           [--parser <name>/<version>] [--format <index-format>] [--reason <text>]
  build <generation-id> --source <path> [--allow-partial]
  validate <generation-id>
  publish <generation-id>
  rollback [<generation-id>]
  retire <generation-id>
  collect <generation-id>
  status
```

| Option | Default | Meaning |
|---|---|---|
| `--state` | `./.smartdocs-reindex` | Folder that holds `generations/` (the generation registry and the `file` pointer), `registry/` (the document registry) and `erasures/` |
| `--qdrant` | none | Qdrant gRPC endpoint. Each generation is the collection `{alias}__{id}`; the active pointer is the Qdrant alias `{alias}` |
| `--azure-search` | none | Azure AI Search endpoint (`https://<service>.search.windows.net`). Each generation is the index `{alias}-{id}`; the active pointer is the search alias `{alias}`. The tool signs in with `AZURE_SEARCH_API_KEY` or, when it is not set, with Entra ID (`DefaultAzureCredential`). Not with `--qdrant` |
| `--pointer` | `alias` with a backend, `file` without | The pointer that `publish` and `rollback` move. `alias` is the backend's alias (API pointer `qdrant-alias` or `azure-search-alias`). `file` is `{state}/generations/pointer.json`, which the API's `file` pointer reads from `SmartDocs:Generations:Directory` |
| `--alias` | `smartdocs` | Logical index name. It must equal the API's `SmartDocs:Generations:Alias` |
| `--tenant` | `default` | Tenant stamped on the documents that `build --source` reads |
| `--embedder` | `offline` | The embedder of `build`. `offline` is the deterministic bag-of-words model **`bag-of-words-256`** (256 dimensions, no network): it can only build a generation discovered with `--model bag-of-words-256 --dimensions 256`. `ollama`, `openai` and `azure-openai` embed with the generation's model through the same client factory as the API |
| `--model`, `--dimensions` | the generation spec's | On any command but `discover` (where they define the spec), the embedder's model (the Azure OpenAI deployment name) and its native vector width. A model or width other than the spec's is refused before the index is created |
| `--endpoint` | Ollama `http://localhost:11434` | The embedder's endpoint: the Ollama server, an OpenAI-compatible base address, or the Azure OpenAI resource (else `AZURE_OPENAI_ENDPOINT`) |

Keys never go on the command line: `--embedder openai` reads `OPENAI_API_KEY`, and `--embedder azure-openai` reads `AZURE_OPENAI_API_KEY` or, when it is not set, signs in with Entra ID (`DefaultAzureCredential`). A variable that is set but empty or blank counts as not set.

`build`, `validate`, `publish`, `rollback` and `collect` need a vector backend. Without `--qdrant` or `--azure-search` the tool refuses them, because an in-memory index would not outlive the process. Only `discover`, `retire` and `status` run without one.

The `--state` folders are the API's own settings: `SmartDocs:Generations:Directory` must name `{state}/generations` and `SmartDocs:Registry:Directory` must name `{state}/registry`. On App Service, run the tool with `--state /home/smartdocs`: the Bicep settings are `/home/smartdocs/generations` and `/home/smartdocs/registry`. A state folder written by an earlier version of the tool holds `documents/` instead of `registry/`; the tool refuses it (exit `1`) and names the move to make (`documents/` to `registry/`).

Exit codes: `0` done; `1` refused (an invalid transition, a lost compare-and-swap, a failed validation, an unknown generation, retention not over); `2` usage error; `3` partial build (a document was rejected or refused as stale), unless `build --allow-partial` accepts it.

With no arguments the tool runs every verb once, offline, over in-memory parts, and exits 0:

```bash
dotnet run --project tools/SmartDocs.Reindex
```

## Scheduled runs

In the Azure deployment the tool also runs on a schedule, as the triggered WebJob `smartdocs-reindex` of the production App Service site. It runs there because the registries live on the site's `/home/smartdocs`, the shared mount every API instance reads: App Service runs a triggered WebJob on one instance per tick, inside the API's container, so the job sees the same folder. The staging slot never runs it (`WEBJOBS_DISABLE_SCHEDULE = 1`, a slot-sticky setting), so there is still one writer.

| Piece | Where |
|---|---|
| Schedule | `reindexSchedule` in `deploy/parameters/<env>.bicepparam`, NCRONTAB with six fields (seconds first), UTC. Default `0 0 2 * * *`, every night at 02:00 UTC. `deploy-prod.yml` writes it into the job's `settings.job`. |
| On/off | `enableScheduledReindex` (default `true`; `false` in `dev.bicepparam`). Off sets `WEBJOBS_DISABLE_SCHEDULE = 1` on the site; on also creates the job's user-assigned identity with Search Service Contributor and Search Index Data Contributor. The API's own identity stays read-only on the index. |
| What a run does | `deploy/webjobs/smartdocs-reindex/run.sh`, steered by `reindexMode` (app setting `REINDEX_MODE`) |
| Installed by | `deploy-prod.yml`, step "Install the scheduled reindex WebJob", into `/home/site/wwwroot/App_Data/jobs/triggered/smartdocs-reindex` |
| Run record | One `customEvents` row `smartdocs.reindex.run` per run (`outcome` = `succeeded`, `failed`, `skipped`; `mode`; `generation`; `detail`), read by the two alert rules above |
| Logs | The WebJob's run log (portal: the site > WebJobs > `smartdocs-reindex` > Logs) |

Every run starts with `status`, then runs `collect` on each `Retired` or `Failed` generation. A `collect` inside the retention period is refused (exit `1`); the job logs the generation as kept and tries again on a later night. With `reindexMode = 'maintain'` (the default) that is the whole run.

With `reindexMode = 'rebuild'`, the run goes on:

1. A generation still `Ready` from an earlier night that nobody published is retired: tonight's candidate supersedes it, and `collect` drops it once its retention ends.
2. If `reindexSourceDirectory` (default `/home/smartdocs/source`) is missing or empty, the run stops with `outcome = skipped`. Nothing in the deployment fills that folder: copy the source documents there, from Blob Storage or your system of record, before you turn `rebuild` on.
3. `discover` with the spec in `REINDEX_SPEC_MODEL`, `REINDEX_SPEC_DIMENSIONS` and `REINDEX_SPEC_CHUNKER` (defaults `text-embedding-3-small`, `1536`, `recursive-800`), then `build` with `--embedder azure-openai` against the API's own `SmartDocs__Llm__Endpoint` and key, then `validate`.
4. With `reindexAutoPublish = true`, `publish`. Otherwise (the default) the generation stays `Ready`, and an operator publishes it after the checks of steps 3 and 4 below, the offline eval gate included. The job does not run the eval gate.

A partial build (exit `3`), a failed `validate` or a failed `publish` ends the run with `outcome = failed` and fires `reindex-failed`. Fix the cause and let the next night retry, or run the verbs by hand.

Every rebuild creates a new physical index and embeds the whole corpus, so it costs embedding calls and an index slot each night. Schedule `rebuild` as often as your sources change, not more.

Known limits of the scheduled path, checked against the App Service WebJobs documentation (`webjobs-create`, `ms.date` 2025-04-17, read 2026-11-25): WebJobs do not run in Alpine-based custom containers, so the API image must be glibc-based (the self-contained `linux-x64` tool needs glibc too); scheduled jobs need Always On, which `appService.bicep` sets. The job reports its run with `curl`; an image without it runs the job but records nothing, and `reindex-missed` fires. `WEBJOBS_IDLE_TIMEOUT` is set to `reindexIdleTimeoutSeconds` (7200 by default) so a long build that waits on embedding calls is not aborted as idle; that setting has not been exercised on a Linux plan from this repository.

### Manual fallback

The verbs of this runbook still run by hand when a cutover needs a person: discovering a new spec, publishing a `Ready` candidate, a `rollback`. From GitHub, dispatch `deploy-prod.yml` with the input `reindex_command` (for example `publish g-20261125-001` or `rollback`). After the deployment, the step "Run the reindex job on the shared /home mount" copies the tool to `/home/site/tools/SmartDocs.Reindex` and runs that one command through the Kudu command API with `--state /home/smartdocs --azure-search <searchEndpoint> --alias smartdocs`, and fails the run on a non-zero exit code. Leave the input empty (the default) and no Kudu command runs. Kudu commands are meant for short verbs: a `build` of a large corpus belongs on the schedule (or a WebJob run you start from the portal), not on a Kudu request. If the scheduled job holds the writer lock at that moment, the tool's single-writer lock refuses the manual command: wait for the run to finish.

## Lifecycle

```text
Discovered -> Preparing -> Validating -> Ready -> Published -> Retired -> Collected
                                    \-> Failed -------------------------> Collected
```

| Command | Transition | What it does |
|---|---|---|
| `discover` | new -> Discovered | Records the spec (embedding profile, chunker, parsers, index format), assigns the id `g-YYYYMMDD-NNN` and the physical name `{alias}__{id}` |
| `build` | Discovered -> Preparing | Creates the physical index and runs the backfill: each source document goes through prepare, validate and publish inside that generation, against the document registry |
| `validate` | Preparing -> Ready or Failed | Runs the size check and every release gate the composition registers |
| `publish` | Ready -> Published | Re-applies the erasure log, then moves the active pointer with a compare-and-swap. The generation it replaces becomes Retired |
| `rollback` | Retired -> Published | Re-applies the erasure log **first**, then moves the pointer back: to the newest retired generation that was once published, or to the one named |
| `retire` | Ready -> Retired | Takes a generation out of the release path without publishing it. The active generation is never retired this way |
| `collect` | Retired or Failed -> Collected | Drops the physical index once the retention period (24 h by default) has passed |
| `status` | none | Prints the active pointer and every generation with its counts, recall and erasure watermark |

## Pre-flight

- Pin the new embedding model to an explicit version (no floating alias). See `faithfulness-degraded.md` for why.
- Confirm the eval baseline (Chapter 23, `eval-baseline.json`) is current for the live generation. It is the gate the new generation must pass.
- Match the tool's pointer to the API's `SmartDocs:Generations:Pointer`, and confirm that `SmartDocs:Generations:Alias` equals the `--alias` you pass the tool:

| API composition and pointer | Tool options |
|---|---|
| `LocalReference` (default pointer `file`) over Qdrant | `--qdrant host:port --pointer file`, with `--state` the parent of `SmartDocs:Generations:Directory` |
| any composition with `qdrant-alias` | `--qdrant host:port` |
| `AzureReference` over Azure AI Search (default pointer `azure-search-alias`) | `--azure-search https://<service>.search.windows.net` |

  A pointer the API does not read is a silent failure: the publish succeeds and the API keeps reading the old generation. `publish` prints the pointer it moved on its second line, so check it against this table (see step 4).

The examples below are labeled with the composition they target. Unless a block says otherwise, they target **LocalReference over Qdrant with the alias pointer** (`SmartDocs:Generations:Pointer` = `qdrant-alias`, alias `smartdocs`): `--qdrant localhost:6334` and the default `--alias smartdocs`. For the other two compositions, keep the command and swap the backend options:

| Label | Composition | Backend options on every command |
|---|---|---|
| *LocalReference, Qdrant alias* | `LocalReference` with `SmartDocs:Generations:Pointer` = `qdrant-alias` | `--qdrant localhost:6334` (alias `smartdocs`) |
| *LocalReference, file pointer* | `LocalReference` with its default pointer `file` | `--qdrant localhost:6334 --pointer file` |
| *AzureReference* | `AzureReference` with its default pointer `azure-search-alias` | `--azure-search https://<service>.search.windows.net` (alias `smartdocs`) |
- Record the current state (*LocalReference, Qdrant alias*):

```bash
dotnet run --project tools/SmartDocs.Reindex -- status --state ./state
```

## Procedure

### 1. Discover the new generation

*LocalReference, Qdrant alias:*

```bash
dotnet run --project tools/SmartDocs.Reindex -- discover \
  --model text-embedding-3-large --dimensions 3072 --chunker recursive-800 \
  --reason "embedding model upgrade" \
  --state ./state --qdrant localhost:6334
```

The tool prints the id it assigned, for example `discovered g-20261119-002 (smartdocs__g-20261119-002) ...`. Use that id in the steps below. Host options (`--state`, `--qdrant`, `--azure-search`, `--pointer`, `--alias`, `--tenant`, `--embedder`, `--endpoint`) may come before or after the command; on `discover`, `--model` and `--dimensions` always define the spec, wherever the command sits. `--chunker` is checked here: an id other than `recursive-<n>` or `sentence-<n>` is a usage error (exit `2`) and nothing is registered. The spec now says `text-embedding-3-large/3072`, so the build must embed with that model: the default offline embedder (`bag-of-words-256`) would be refused.

### 2. Build it

*LocalReference, Qdrant alias:*

```bash
dotnet run --project tools/SmartDocs.Reindex -- build g-20261119-002 \
  --source ./data/hr-policies --state ./state --qdrant localhost:6334 \
  --embedder azure-openai --endpoint https://my-aoai.openai.azure.com --model text-embedding-3-large
```

`--model` names the Azure OpenAI deployment; it must equal the spec's model id, so name the deployment after the model. The build reads `--source` with the chunker the spec names (`recursive-<n>` or `sentence-<n>`; an unknown id is refused) and stamps each file with the first spec parser that reads its extension (`plain-text` reads `*.txt` and `*.md`, `markdown*` reads `*.md`).

The spec's parser entries (`--parser <name>/<version>`) are identity labels only: the build does not choose a parser by them. Every file is read as UTF-8 text; the name only decides which extensions are read and which identity is stamped on each revision, and so its version.

The result line counts the documents `published`, `unchanged`, `rejected`, `stale` and `skipped`, and each problem follows on its own `  ! ` line. A rejected document failed its document contract (Chapter 5); a stale one is older than the revision the generation already holds. Either one makes `build` exit `3`: the generation is missing documents, so fix the source and run `build` again. The backfill is idempotent. Pass `--allow-partial` only when you accept a generation without those documents; `build` then exits `0`.

### 3. Validate it

*LocalReference, Qdrant alias:*

```bash
dotnet run --project tools/SmartDocs.Reindex -- validate g-20261119-002 --state ./state --qdrant localhost:6334
```

Exit `0` means `Ready`. Exit `1` means `Failed`, and the problems are printed: stop, and do **not** publish. The command-line composition registers the size check only; it has no recall gate over the new generation. So also run the offline eval gate on the configuration change before you publish, and do not continue unless it passes. The gate runs the HR gold set over its own offline index and compares the result with the baseline; it does not read the generation you just built.

*Any composition (the gate does not read the generation):*

```bash
dotnet run --project tools/eval-runner -c Release -- --gate --generator offline \
  --baseline eval-baseline.json --report eval-report.json
```

### 4. Publish it

*LocalReference, Qdrant alias:*

```bash
dotnet run --project tools/SmartDocs.Reindex -- publish g-20261119-002 --state ./state --qdrant localhost:6334
```

```text
published g-20261119-002: pointer -> smartdocs__g-20261119-002 (published; erasures re-applied: ...)
  pointer moved: alias smartdocs (qdrant-alias)
```

*LocalReference, file pointer:*

```bash
dotnet run --project tools/SmartDocs.Reindex -- publish g-20261119-002 --state ./state --qdrant localhost:6334 --pointer file
```

```text
published g-20261119-002: pointer -> smartdocs__g-20261119-002 (published; erasures re-applied: ...)
  pointer moved: file ./state/generations
```

*AzureReference:*

```bash
dotnet run --project tools/SmartDocs.Reindex -- publish g-20261119-002 --state ./state --azure-search https://<service>.search.windows.net
```

```text
published g-20261119-002: pointer -> smartdocs__g-20261119-002 (published; erasures re-applied: ...)
  pointer moved: alias smartdocs (azure-search-alias)
```

The second line names the pointer the tool moved: the alias and its kind, or the `{state}/generations` folder of the file pointer. It must be the pointer the API reads (the table in Pre-flight); if it is not, the API is still reading the old generation. Requests that start after this line read the new generation. Requests already running finish on the generation they pinned. If another writer moved the pointer first, the compare-and-swap is refused with exit `1`: run `status`, then decide.

### 5. Keep the previous generation for one retention period

The previous generation is now `Retired` and still queryable. Leave it while you watch production (see Verification). Once the retention period is over, drop it:

*LocalReference, Qdrant alias:*

```bash
dotnet run --project tools/SmartDocs.Reindex -- collect g-20261119-001 --state ./state --qdrant localhost:6334
```

A `collect` before the retention period ends is refused (exit `1`).

## Verification

- `status` shows the new generation `Published`, marked `*`, with the expected document and chunk counts.
- The API's `GET /health/composition` passes every startup check for its named composition.
- Faithfulness stays at or above its pre-cutover level, and p95 retrieval latency is unchanged. A larger vector dimension can raise it.

```kql
// Faithfulness should hold flat across the cutover timestamp: no step down
customMetrics
| where timestamp > ago(2d) and name == "rag.faithfulness.sample"
| summarize avg(value) by bin(timestamp, 1h)
| render timechart
```

## Rollback

*LocalReference, Qdrant alias* (swap the backend options for the other compositions, as in Pre-flight):

```bash
dotnet run --project tools/SmartDocs.Reindex -- rollback --state ./state --qdrant localhost:6334
```

`rollback` re-applies every GDPR erasure recorded since the target generation was built **before** the pointer moves, so a rollback never brings erased text back. From the offline demo, after one erasure:

```text
rolled back to g-20261119-001: pointer -> smartdocs__g-20261119-001 (rolled back; erasures re-applied: 1 document(s); after erasure: 5 document(s), 5 chunk(s))
```

## Known gaps

- None known.

## Escalation

- The new generation fails `validate` or the eval gate twice after config fixes: page the retrieval owner. Do not publish.
- Faithfulness or recall regresses in production after publish despite a passing gate: run `rollback` at once, then ask the eval and quality team for a baseline review (`faithfulness-degraded.md`).
- `build` cannot finish (persistent embedding errors or quota): check Azure OpenAI headroom and 429s, then escalate to the platform lead.
