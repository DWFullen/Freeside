# App metric alerts (#121; AGENTS.md §7.5, invariant 14). The app exports its
# OpenTelemetry metrics to App Insights (TelemetrySetup), which lands them in
# the workspace's AppMetrics table: Name is the instrument name, and Sum and
# Max are per export interval (counters are deltas). Each rule reads that
# table, so an alert never needs a key or the App Insights API.
locals {
  app_metric_alerts = {
    webhook-rejections = {
      description = "Webhook deliveries failing verification (bad signature, unknown store, malformed). A few are noise; a burst is a probe or a rotated secret (AGENTS.md invariant 6)."
      severity    = 2
      frequency   = "PT15M"
      window      = "PT15M"
      query       = "AppMetrics | where Name == 'freeside.webhooks.rejected' | summarize Value = sum(Sum)"
      operator    = "GreaterThan"
      threshold   = 5
    }
    reconciliation-drift = {
      description = "The daily comparison found the rails and the ledger disagreeing. Nothing moves until an operator looks (AGENTS.md §4.6, invariant 15)."
      severity    = 1
      frequency   = "PT1H"
      window      = "PT1H"
      query       = "AppMetrics | where Name == 'freeside.reconciliation.drift' | summarize Value = sum(Sum)"
      operator    = "GreaterThan"
      threshold   = 0
    }
    missed-webhooks = {
      description = "Polling found invoice changes no webhook reported. Check the BTCPay webhook and the Tor path (runbook: missed webhooks)."
      severity    = 3
      frequency   = "PT1H"
      window      = "PT1H"
      query       = "AppMetrics | where Name == 'freeside.reconciliation.caught' | summarize Value = sum(Sum)"
      operator    = "GreaterThan"
      threshold   = 3
    }
    breaker-opened = {
      description = "A payment rail's circuit breaker opened, so checkout is failing over to developers' backup rails (project.md §4.2, P8)."
      severity    = 2
      frequency   = "PT5M"
      window      = "PT5M"
      query       = "AppMetrics | where Name == 'freeside.rail.breaker.opened' | summarize Value = sum(Sum)"
      operator    = "GreaterThan"
      threshold   = 0
    }
    queue-lag = {
      description = "An inbox, outbox or job row waited more than 5 minutes for its first attempt: the worker is down or behind."
      severity    = 2
      frequency   = "PT15M"
      window      = "PT15M"
      query       = "AppMetrics | where Name == 'freeside.queue.lag' | summarize Value = max(Max)"
      operator    = "GreaterThan"
      threshold   = 300000
    }
    queue-dead = {
      description = "A queue row ran out of attempts and went Dead. It needs an operator (runbook: missed webhooks and replay)."
      severity    = 2
      frequency   = "PT15M"
      window      = "PT15M"
      query       = "AppMetrics | where Name == 'freeside.queue.dead' | summarize Value = sum(Sum)"
      operator    = "GreaterThan"
      threshold   = 0
    }
    node-not-synced = {
      description = "BTCPay has reported its node as not synchronized for 30 minutes, so on-chain checkout is held."
      severity    = 1
      frequency   = "PT10M"
      window      = "PT30M"
      query       = "AppMetrics | where Name == 'freeside.btcpay.synchronized' | summarize Value = max(Max)"
      operator    = "LessThan"
      threshold   = 1
    }
  }
}

resource "azurerm_monitor_scheduled_query_rules_alert_v2" "app" {
  for_each = local.app_metric_alerts

  name                 = "alert-${local.name}-${each.key}"
  resource_group_name  = var.resource_group_name
  location             = var.location
  description          = each.value.description
  severity             = each.value.severity
  evaluation_frequency = each.value.frequency
  window_duration      = each.value.window
  scopes               = [module.log_analytics.resource_id]
  tags                 = var.tags

  # AppMetrics only exists once the app has sent something; validating the
  # query before the first deploy would fail.
  skip_query_validation   = true
  auto_mitigation_enabled = true

  criteria {
    query                   = each.value.query
    time_aggregation_method = "Total"
    metric_measure_column   = "Value"
    operator                = each.value.operator
    threshold               = each.value.threshold

    failing_periods {
      number_of_evaluation_periods             = 1
      minimum_failing_periods_to_trigger_alert = 1
    }
  }

  action {
    action_groups = [module.action_group.resource_id]
  }
}
