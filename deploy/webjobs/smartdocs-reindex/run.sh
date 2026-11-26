#!/bin/sh
# deploy/webjobs/smartdocs-reindex/run.sh — the scheduled reindex run (a triggered WebJob).
#
# deploy-prod.yml installs this file, the self-contained linux-x64 smartdocs-reindex tool and a
# settings.job carrying the schedule (main.bicep output reindexSchedule) under
# /home/site/wwwroot/App_Data/jobs/triggered/smartdocs-reindex on the production site. App
# Service runs it on one instance per tick, inside the API's container, so it sees the same
# /home/smartdocs the API reads. It is the single writer of the registries there (design Q6):
# the tool's single-writer lock refuses a second writer (a manual run at the same time).
#
# Every run:
#   1. status;
#   2. collect every Retired or Failed generation; a collect inside the retention period is
#      refused (exit 1) and the generation is kept for a later night;
#   3. REINDEX_MODE=rebuild only: retire generations still Ready from an earlier night, then
#      discover + build + validate a new generation from REINDEX_SOURCE, and publish it when
#      REINDEX_AUTO_PUBLISH=true. A missing or empty REINDEX_SOURCE skips the rebuild.
# Then it records one customEvents row `smartdocs.reindex.run` (outcome succeeded | failed |
# skipped) in Application Insights, which the alert rules in deploy/modules/alerts.bicep read.
#
# Settings (App Service app settings, set by appService.bicep): REINDEX_MODE,
# REINDEX_AUTO_PUBLISH, REINDEX_SOURCE, REINDEX_SPEC_MODEL, REINDEX_SPEC_DIMENSIONS,
# REINDEX_SPEC_CHUNKER, REINDEX_IDENTITY_CLIENT_ID, plus the API's own SmartDocs__* settings
# for the backend, the embedder and the alias. Runbook: docs/runbooks/reindex-cutover.md.

set -u

JOB_DIR=$(cd "$(dirname "$0")" && pwd)
TOOL="$JOB_DIR/smartdocs-reindex"
STATE=/home/smartdocs
MODE=${REINDEX_MODE:-maintain}
AUTO_PUBLISH=${REINDEX_AUTO_PUBLISH:-false}
SOURCE=${REINDEX_SOURCE:-/home/smartdocs/source}
ALIAS=${SmartDocs__Generations__Alias:-smartdocs}
BACKEND=${SmartDocs__Retrieval__Backend:-azure-search}

outcome=succeeded
detail=""
generation=""

log() { printf '%s smartdocs-reindex-job: %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"; }

# The tool's process alone signs in with the job's user-assigned identity: DefaultAzureCredential
# reads AZURE_CLIENT_ID. The API keeps its system-assigned identity.
if [ -n "${REINDEX_IDENTITY_CLIENT_ID:-}" ]; then
  export AZURE_CLIENT_ID="$REINDEX_IDENTITY_CLIENT_ID"
fi
# The embedder key is the API's own setting (a Key Vault reference App Service resolves).
if [ -n "${SmartDocs__Llm__ApiKey:-}" ] && [ -z "${AZURE_OPENAI_API_KEY:-}" ]; then
  export AZURE_OPENAI_API_KEY="$SmartDocs__Llm__ApiKey"
fi

case "$BACKEND" in
  azure-search)
    BACKEND_ARGS="--azure-search ${SmartDocs__Retrieval__AzureSearch__Endpoint:-}"
    [ -n "${SmartDocs__Retrieval__AzureSearch__Endpoint:-}" ] || { outcome=failed; detail="SmartDocs__Retrieval__AzureSearch__Endpoint is empty"; }
    ;;
  qdrant)
    BACKEND_ARGS="--qdrant ${SmartDocs__Retrieval__Qdrant__Host:-}:${SmartDocs__Retrieval__Qdrant__Port:-6334}"
    [ -n "${SmartDocs__Retrieval__Qdrant__Host:-}" ] || { outcome=failed; detail="SmartDocs__Retrieval__Qdrant__Host is empty"; }
    ;;
  *)
    outcome=failed
    detail="unsupported backend '$BACKEND' for the scheduled job"
    BACKEND_ARGS=""
    ;;
esac

# Run one verb with the host options; its output goes to the WebJob log.
reindex() {
  # shellcheck disable=SC2086 # BACKEND_ARGS is two words on purpose.
  "$TOOL" "$@" --state "$STATE" $BACKEND_ARGS --alias "$ALIAS"
}

report() {
  log "outcome=$outcome mode=$MODE generation=${generation:--} $detail"
  # customEvents row through the Application Insights ingestion endpoint (needs curl in the image).
  cs=${APPLICATIONINSIGHTS_CONNECTION_STRING:-}
  ikey=$(printf '%s' "$cs" | tr ';' '\n' | sed -n 's/^InstrumentationKey=//p')
  endpoint=$(printf '%s' "$cs" | tr ';' '\n' | sed -n 's/^IngestionEndpoint=//p')
  if [ -z "$ikey" ] || [ -z "$endpoint" ]; then
    log "no Application Insights connection string: run not recorded"
    return
  fi
  if ! command -v curl >/dev/null 2>&1; then
    log "curl not found in the container: run not recorded (alert-smartdocs-*-reindex-missed will fire)"
    return
  fi
  safe_detail=$(printf '%s' "$detail" | tr '"\\' "''" | tr -d '\r\n')
  body=$(printf '[{"name":"Microsoft.ApplicationInsights.Event","time":"%s","iKey":"%s","data":{"baseType":"EventData","baseData":{"ver":2,"name":"smartdocs.reindex.run","properties":{"outcome":"%s","mode":"%s","generation":"%s","detail":"%s"}}}}]' \
    "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$ikey" "$outcome" "$MODE" "$generation" "$safe_detail")
  # Tests and local runs set SMARTDOCS_TELEMETRY_DRY_RUN=1: print the event, never send it.
  if [ "${SMARTDOCS_TELEMETRY_DRY_RUN:-0}" = 1 ]; then
    log "dry run: would POST to ${endpoint%/}/v2/track: $body"
    return
  fi
  curl -sS -o /dev/null -w '%{http_code}\n' -X POST -H 'Content-Type: application/json' \
    --data "$body" "${endpoint%/}/v2/track" || log "could not record the run in Application Insights"
}

finish() {
  report
  [ "$outcome" = failed ] && exit 1
  exit 0
}

[ "$outcome" = failed ] && finish
[ -x "$TOOL" ] || chmod +x "$TOOL" 2>/dev/null
[ -x "$TOOL" ] || { outcome=failed; detail="$TOOL is missing or not executable"; finish; }

log "mode=$MODE backend=$BACKEND alias=$ALIAS state=$STATE"
status_out=$(reindex status) || { outcome=failed; detail="status failed"; printf '%s\n' "$status_out"; finish; }
printf '%s\n' "$status_out"

# Status lines: "<*| > <id>  <State>  ...". Collect every Retired/Failed generation.
for id in $(printf '%s\n' "$status_out" | grep -oE 'g-[0-9]{8}-[0-9]{3}[[:space:]]+(Retired|Failed)' | awk '{print $1}'); do
  if reindex collect "$id"; then
    log "collected $id"
  else
    log "kept $id (retention not over, or refused: see the line above)"
  fi
done

if [ "$MODE" != rebuild ]; then
  finish
fi

if [ ! -d "$SOURCE" ] || [ -z "$(ls -A "$SOURCE" 2>/dev/null)" ]; then
  outcome=skipped
  detail="rebuild skipped: $SOURCE is missing or empty"
  finish
fi

# A generation left Ready by an earlier unpublished night is superseded by tonight's.
for id in $(printf '%s\n' "$status_out" | grep -oE 'g-[0-9]{8}-[0-9]{3}[[:space:]]+Ready' | awk '{print $1}'); do
  reindex retire "$id" && log "retired superseded candidate $id"
done

discovered=$(reindex discover --model "${REINDEX_SPEC_MODEL:?}" --dimensions "${REINDEX_SPEC_DIMENSIONS:?}" \
  --chunker "${REINDEX_SPEC_CHUNKER:?}" --reason "scheduled rebuild") || { outcome=failed; detail="discover failed"; printf '%s\n' "$discovered"; finish; }
printf '%s\n' "$discovered"
generation=$(printf '%s\n' "$discovered" | sed -n 's/^discovered \(g-[0-9]\{8\}-[0-9]\{3\}\).*/\1/p')
[ -n "$generation" ] || { outcome=failed; detail="could not read the discovered generation id"; finish; }

EMBED_ARGS="--embedder azure-openai --endpoint ${SmartDocs__Llm__Endpoint:-} --model $REINDEX_SPEC_MODEL"
# shellcheck disable=SC2086
reindex build "$generation" --source "$SOURCE" $EMBED_ARGS || { rc=$?; outcome=failed; detail="build exited $rc (3 = partial: fix the source)"; finish; }
# shellcheck disable=SC2086
reindex validate "$generation" $EMBED_ARGS || { outcome=failed; detail="validate failed: not published"; finish; }

if [ "$AUTO_PUBLISH" = true ]; then
  # shellcheck disable=SC2086
  reindex publish "$generation" $EMBED_ARGS || { outcome=failed; detail="publish failed"; finish; }
  detail="published"
else
  detail="Ready, awaiting an operator publish (reindex-cutover.md step 4)"
fi
finish
