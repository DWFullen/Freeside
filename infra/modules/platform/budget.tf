# Monthly budget per environment (decision on #16). Alerts only: nothing is
# stopped when it is reached, because stopping prod would stop sales (P8).

# No AVM module: none is published for consumption budgets.
resource "azurerm_consumption_budget_resource_group" "monthly" {
  name              = "budget-${local.name}"
  resource_group_id = local.rg_id
  amount            = var.settings.monthly_budget_usd
  time_grain        = "Monthly"

  time_period {
    start_date = "2027-01-01T00:00:00Z"
  }

  dynamic "notification" {
    for_each = {
      actual_50    = { threshold = 50, type = "Actual" }
      actual_80    = { threshold = 80, type = "Actual" }
      actual_100   = { threshold = 100, type = "Actual" }
      forecast_100 = { threshold = 100, type = "Forecasted" }
    }
    content {
      enabled        = true
      threshold      = notification.value.threshold
      threshold_type = notification.value.type
      operator       = "GreaterThanOrEqualTo"
      contact_groups = [module.action_group.resource_id]
      contact_roles  = ["Owner"]
    }
  }

  lifecycle {
    # Azure moves the start date forward; it is only an anchor.
    ignore_changes = [time_period]
  }
}
