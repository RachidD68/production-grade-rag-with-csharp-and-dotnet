// Microsoft.Insights/actionGroups + metricAlerts + scheduledQueryRules — the alert rules the
// runbooks in docs/runbooks/ answer. Thresholds and tuning: docs/operations/alerts.md.
//
// Every rule reads a signal the deployed shape emits today:
//   - AppServiceHTTPLogs (the App Service front end's request log, sent to Log Analytics by
//     the diagnostic settings in appService.bicep): 5xx share and p95 latency of /api/ask,
//     for the production site and for the blue-green 'staging' slot;
//   - the Cosmos DB platform metric TotalRequests split by StatusCode (429 = throttled);
//   - the customEvents record `smartdocs.reindex.run` that deploy/webjobs/smartdocs-reindex/run.sh
//     sends to Application Insights after each scheduled reindex run.
// The API emits its OpenTelemetry meters (cost, cache, audit-writer lag, faithfulness samples) but
// exports them only over OTLP when OTEL_EXPORTER_OTLP_ENDPOINT is set; no Azure Monitor exporter is
// pinned, so no rule here reads them (docs/operations/alerts.md, "Signals with no rule").
//
// Receivers are parameters and empty by default: with no receiver, no action group is created
// and the rules still fire (visible in Azure Monitor > Alerts) without notifying anyone.

@description('Logical environment name (dev, staging, prod). Used as a name suffix.')
param environment string

@description('Azure region of the log alert rules (scheduled query rules are regional).')
param location string = resourceGroup().location

@description('Resource id of the Log Analytics workspace that receives AppServiceHTTPLogs.')
param workspaceId string

@description('Resource id of the Application Insights component (customEvents).')
param appInsightsId string

@description('Resource id of the App Service site that runs SmartDocs.Api.')
param siteId string

@description('Resource id of the blue-green staging slot of that site.')
param slotId string

@description('Resource id of the Cosmos DB account (audit log, incident register, consent registry).')
param cosmosId string

@description('Create the reindex-run rules (only meaningful when the scheduled reindex WebJob is deployed).')
param scheduledReindex bool = true

// --- Receivers (empty by default; no address or URL is hard-coded) -------------------------
@description('Paging receivers by e-mail: [{ name: string, emailAddress: string }]. Used by the Sev 1-2 rules and the canary rule.')
param pageEmailReceivers array = []

@description('Paging receivers by webhook (an on-call tool\'s inbound URL): [{ name: string, serviceUri: string }].')
param pageWebhookReceivers array = []

@description('Non-paging receivers by e-mail (quality / platform owners): [{ name: string, emailAddress: string }]. Used by the reindex rules.')
param notifyEmailReceivers array = []

@description('Non-paging receivers by webhook: [{ name: string, serviceUri: string }].')
param notifyWebhookReceivers array = []

// --- Thresholds (defaults come from the runbooks; tune per docs/operations/alerts.md) ------
@description('error-rate-high.md: 5xx share of /api/ask requests, in percent, over the window.')
param errorRatePercentThreshold int = 2

@description('p95-latency-high.md: p95 of POST /api/ask (non-streaming), in milliseconds, over the window.')
param latencyP95MsThreshold int = 3000

@description('canary-rollback.md: 5xx share of /api/ask on the staging slot, in percent.')
param canaryErrorRatePercentThreshold int = 2

@description('Minimum /api/ask requests in a window before a ratio or a percentile is judged (avoids firing on two requests).')
param minRequestsPerWindow int = 20

@description('Minimum /api/ask requests on the staging slot in a window before the canary rule judges it.')
param minCanaryRequestsPerWindow int = 10

@description('audit-log-lag.md: Cosmos DB requests answered 429 (throttled) in 5 minutes.')
param cosmosThrottledRequestsThreshold int = 50

@description('reindex-cutover.md: window with no smartdocs.reindex.run record before the missed-run rule fires (ISO 8601; P2D = two missed nightly runs).')
param reindexMissedWindow string = 'P2D'

var tags = {
  environment: environment
  app: 'smartdocs'
}

var prefix = 'alert-smartdocs-${environment}'
var hasPageReceivers = length(pageEmailReceivers) + length(pageWebhookReceivers) > 0
var hasNotifyReceivers = length(notifyEmailReceivers) + length(notifyWebhookReceivers) > 0

resource pageGroup 'Microsoft.Insights/actionGroups@2023-01-01' = if (hasPageReceivers) {
  name: 'ag-smartdocs-${environment}-page'
  location: 'Global'
  tags: tags
  properties: {
    groupShortName: take('sd-${environment}-pg', 12)
    enabled: true
    emailReceivers: [
      for r in pageEmailReceivers: {
        name: r.name
        emailAddress: r.emailAddress
        useCommonAlertSchema: true
      }
    ]
    webhookReceivers: [
      for r in pageWebhookReceivers: {
        name: r.name
        serviceUri: r.serviceUri
        useCommonAlertSchema: true
      }
    ]
  }
}

resource notifyGroup 'Microsoft.Insights/actionGroups@2023-01-01' = if (hasNotifyReceivers) {
  name: 'ag-smartdocs-${environment}-notify'
  location: 'Global'
  tags: tags
  properties: {
    groupShortName: take('sd-${environment}-nt', 12)
    enabled: true
    emailReceivers: [
      for r in notifyEmailReceivers: {
        name: r.name
        emailAddress: r.emailAddress
        useCommonAlertSchema: true
      }
    ]
    webhookReceivers: [
      for r in notifyWebhookReceivers: {
        name: r.name
        serviceUri: r.serviceUri
        useCommonAlertSchema: true
      }
    ]
  }
}

var pageActions = hasPageReceivers ? [pageGroup.id] : []
var notifyActions = hasNotifyReceivers ? [notifyGroup.id] : []

// AppServiceHTTPLogs keeps _ResourceId in lower case; =~ compares case-insensitively.
var siteFilter = '| where _ResourceId =~ \'${siteId}\''
var slotFilter = '| where _ResourceId =~ \'${slotId}\''

// 1. error-rate-high.md — 5xx share of /api/ask and /api/ask/stream on the production site.
resource errorRate 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: '${prefix}-error-rate'
  location: location
  tags: tags
  properties: {
    displayName: 'SmartDocs ${environment}: /api/ask 5xx rate > ${errorRatePercentThreshold}%'
    description: 'Runbook: docs/runbooks/error-rate-high.md. 5xx share of POST /api/ask and /api/ask/stream on the production site above ${errorRatePercentThreshold}% over 5 minutes (at least ${minRequestsPerWindow} requests). Source: AppServiceHTTPLogs.'
    severity: 1
    enabled: true
    // The AppServiceHTTPLogs table appears on the first request the diagnostic setting ships;
    // without this a first deployment would fail validating a query over a table not yet there.
    skipQueryValidation: true
    scopes: [
      workspaceId
    ]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT5M'
    criteria: {
      allOf: [
        {
          query: join([
            'AppServiceHTTPLogs'
            siteFilter
            '| where CsUriStem startswith "/api/ask"'
            '| summarize total = count(), failed = countif(ScStatus >= 500)'
            '| where total >= ${minRequestsPerWindow}'
            '| extend errorPercent = 100.0 * failed / total'
            '| where errorPercent > ${errorRatePercentThreshold}'
          ], '\n')
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    autoMitigate: true
    actions: {
      actionGroups: pageActions
    }
  }
}

// 2. p95-latency-high.md — p95 of the non-streaming POST /api/ask over 10 minutes. The
// streaming route is left out: its TimeTaken is the whole stream, not time to first token.
resource latencyP95 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: '${prefix}-latency-p95'
  location: location
  tags: tags
  properties: {
    displayName: 'SmartDocs ${environment}: /api/ask p95 > ${latencyP95MsThreshold} ms'
    description: 'Runbook: docs/runbooks/p95-latency-high.md. p95 TimeTaken of POST /api/ask (non-streaming) on the production site above ${latencyP95MsThreshold} ms over 10 minutes (at least ${minRequestsPerWindow} requests). Source: AppServiceHTTPLogs.'
    severity: 1
    enabled: true
    // The AppServiceHTTPLogs table appears on the first request the diagnostic setting ships;
    // without this a first deployment would fail validating a query over a table not yet there.
    skipQueryValidation: true
    scopes: [
      workspaceId
    ]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT10M'
    criteria: {
      allOf: [
        {
          query: join([
            'AppServiceHTTPLogs'
            siteFilter
            '| where CsMethod == "POST" and CsUriStem == "/api/ask"'
            '| summarize p95 = percentile(TimeTaken, 95), total = count()'
            '| where total >= ${minRequestsPerWindow}'
            '| project p95'
          ], '\n')
          timeAggregation: 'Maximum'
          metricMeasureColumn: 'p95'
          operator: 'GreaterThan'
          threshold: latencyP95MsThreshold
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    autoMitigate: true
    actions: {
      actionGroups: pageActions
    }
  }
}

// 3. canary-rollback.md — 5xx share of /api/ask on the blue-green staging slot (the canary
// before the swap; the previous version after it).
resource canaryErrors 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: '${prefix}-canary-errors'
  location: location
  tags: tags
  properties: {
    displayName: 'SmartDocs ${environment}: staging slot /api/ask 5xx rate > ${canaryErrorRatePercentThreshold}%'
    description: 'Runbook: docs/runbooks/canary-rollback.md. 5xx share of /api/ask on the staging slot above ${canaryErrorRatePercentThreshold}% over 5 minutes (at least ${minCanaryRequestsPerWindow} requests). Source: AppServiceHTTPLogs of the slot.'
    severity: 3
    enabled: true
    // The AppServiceHTTPLogs table appears on the first request the diagnostic setting ships;
    // without this a first deployment would fail validating a query over a table not yet there.
    skipQueryValidation: true
    scopes: [
      workspaceId
    ]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT5M'
    criteria: {
      allOf: [
        {
          query: join([
            'AppServiceHTTPLogs'
            slotFilter
            '| where CsUriStem startswith "/api/ask"'
            '| summarize total = count(), failed = countif(ScStatus >= 500)'
            '| where total >= ${minCanaryRequestsPerWindow}'
            '| extend errorPercent = 100.0 * failed / total'
            '| where errorPercent > ${canaryErrorRatePercentThreshold}'
          ], '\n')
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    autoMitigate: true
    actions: {
      actionGroups: pageActions
    }
  }
}

// 4. audit-log-lag.md — Cosmos DB throttling. The writer's lag reaches Azure Monitor only through OTLP; a
// throttled audit container is the cause that runbook checks first, so this is its early warning.
resource cosmosThrottling 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: '${prefix}-cosmos-throttling'
  location: 'global'
  tags: tags
  properties: {
    description: 'Runbook: docs/runbooks/audit-log-lag.md. Cosmos DB requests answered 429 (throttled) above ${cosmosThrottledRequestsThreshold} in 5 minutes. Early warning for audit-log lag: the lag metric reaches Azure Monitor only through an OTLP collector.'
    severity: 2
    enabled: true
    scopes: [
      cosmosId
    ]
    evaluationFrequency: 'PT1M'
    windowSize: 'PT5M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          criterionType: 'StaticThresholdCriterion'
          name: 'throttled-requests'
          metricNamespace: 'Microsoft.DocumentDB/databaseAccounts'
          metricName: 'TotalRequests'
          dimensions: [
            {
              name: 'StatusCode'
              operator: 'Include'
              values: [
                '429'
              ]
            }
          ]
          operator: 'GreaterThan'
          threshold: cosmosThrottledRequestsThreshold
          timeAggregation: 'Count'
        }
      ]
    }
    autoMitigate: true
    actions: [
      for id in pageActions: {
        actionGroupId: id
      }
    ]
  }
}

// 5. reindex-cutover.md — a scheduled reindex run reported failure.
resource reindexFailed 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = if (scheduledReindex) {
  name: '${prefix}-reindex-failed'
  location: location
  tags: tags
  properties: {
    displayName: 'SmartDocs ${environment}: scheduled reindex run failed'
    description: 'Runbook: docs/runbooks/reindex-cutover.md ("Scheduled runs"). At least one smartdocs.reindex.run record with outcome = failed in the last hour. Source: customEvents written by deploy/webjobs/smartdocs-reindex/run.sh.'
    severity: 3
    enabled: true
    skipQueryValidation: true
    scopes: [
      appInsightsId
    ]
    evaluationFrequency: 'PT1H'
    windowSize: 'PT1H'
    criteria: {
      allOf: [
        {
          query: join([
            'customEvents'
            '| where name == "smartdocs.reindex.run"'
            '| where tostring(customDimensions.outcome) == "failed"'
          ], '\n')
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    autoMitigate: false
    actions: {
      actionGroups: notifyActions
    }
  }
}

// 6. reindex-cutover.md — no scheduled run reported at all (job stopped, schedule disabled,
// WebJob not installed, or no curl in the container to report with).
resource reindexMissed 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = if (scheduledReindex) {
  name: '${prefix}-reindex-missed'
  location: location
  tags: tags
  properties: {
    displayName: 'SmartDocs ${environment}: no scheduled reindex run reported'
    description: 'Runbook: docs/runbooks/reindex-cutover.md ("Scheduled runs"). No smartdocs.reindex.run record of any outcome within ${reindexMissedWindow}. Source: customEvents written by deploy/webjobs/smartdocs-reindex/run.sh.'
    severity: 3
    enabled: true
    skipQueryValidation: true
    scopes: [
      appInsightsId
    ]
    evaluationFrequency: 'PT1H'
    windowSize: reindexMissedWindow
    criteria: {
      allOf: [
        {
          query: join([
            'customEvents'
            '| where name == "smartdocs.reindex.run"'
          ], '\n')
          timeAggregation: 'Count'
          operator: 'LessThan'
          threshold: 1
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    autoMitigate: true
    actions: {
      actionGroups: notifyActions
    }
  }
}

output pageActionGroupId string = hasPageReceivers ? pageGroup.id : ''
output notifyActionGroupId string = hasNotifyReceivers ? notifyGroup.id : ''
output ruleNames array = concat(
  [
    errorRate.name
    latencyP95.name
    canaryErrors.name
    cosmosThrottling.name
  ],
  scheduledReindex ? [
    '${prefix}-reindex-failed'
    '${prefix}-reindex-missed'
  ] : []
)
