# TFLint configuration for every Terraform root under infra/ (ADR 0012).
# Run from a root with: tflint --config "$(git rev-parse --show-toplevel)/infra/.tflint.hcl"
config {
  call_module_type = "none"
}

plugin "terraform" {
  enabled = true
  preset  = "all"
}

plugin "azurerm" {
  enabled = true
  version = "0.33.0"
  source  = "github.com/terraform-linters/tflint-ruleset-azurerm"
}

# Providers that only AVM modules use (modtm, time, random) are still declared
# in each root so they get exact pins (ADR 0012), so this rule is off.
rule "terraform_unused_required_providers" {
  enabled = false
}
