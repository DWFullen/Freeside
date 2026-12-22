variable "environment" {
  description = "dev, uat or prod."
  type        = string
}

variable "cloudflare_account_id" {
  description = "PLACEHOLDER(cloudflare-account-id): the Cloudflare account ID (GitHub variable CLOUDFLARE_ACCOUNT_ID)."
  type        = string

  validation {
    condition     = can(regex("^[0-9a-f]{32}$", var.cloudflare_account_id))
    error_message = "cloudflare_account_id must be a 32-character Cloudflare account ID."
  }
}

variable "public_host" {
  description = "The site's canonical host; the only origin allowed by CORS."
  type        = string
}

variable "lock_indefinitely" {
  description = "true in prod: published builds can never be overwritten or deleted. Elsewhere they are locked for 30 days so test buckets can be cleaned."
  type        = bool
}
