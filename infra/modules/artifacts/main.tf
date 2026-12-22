# Artifact storage and delivery on Cloudflare R2 (ADR 0004, PR 9, #39).
# Builds are promoted from quarantine to sha256/<hex> and never change
# (AGENTS.md invariant 13, project.md P3). R2 S3 credentials are created
# outside Terraform, because their secret would land in state (ADR 0012
# rule 5).
#
# No AVM module for any resource here: AVM covers Azure only.

resource "cloudflare_r2_bucket" "builds" {
  account_id    = var.cloudflare_account_id
  name          = "freeside-${var.environment}-builds"
  location      = "enam" # Eastern North America, near the buyers (P5) and eastus2
  storage_class = "Standard"

  lifecycle {
    prevent_destroy = true
  }
}

# Browsers fetch builds with presigned GETs from the site's own pages.
resource "cloudflare_r2_bucket_cors" "builds" {
  account_id  = var.cloudflare_account_id
  bucket_name = cloudflare_r2_bucket.builds.name

  rules = [{
    allowed = {
      methods = ["GET", "HEAD"]
      origins = ["https://${var.public_host}"]
      headers = ["range", "if-none-match", "if-modified-since"]
    }
    expose_headers  = ["content-length", "content-range", "accept-ranges", "etag"]
    max_age_seconds = 3600
  }]
}

# Only abort incomplete multipart uploads. Nothing ever expires (P3).
resource "cloudflare_r2_bucket_lifecycle" "builds" {
  account_id  = var.cloudflare_account_id
  bucket_name = cloudflare_r2_bucket.builds.name

  rules = [{
    id         = "abort-incomplete-multipart"
    enabled    = true
    conditions = { prefix = "" }
    abort_multipart_uploads_transition = {
      condition = { type = "Age", max_age = 7 * 24 * 60 * 60 }
    }
  }]
}

# Bucket lock: objects under sha256/ can't be overwritten or deleted (#108).
resource "cloudflare_r2_bucket_lock" "builds" {
  account_id  = var.cloudflare_account_id
  bucket_name = cloudflare_r2_bucket.builds.name

  rules = [{
    id      = "published-builds-immutable"
    enabled = true
    prefix  = "sha256/"
    condition = {
      type            = var.lock_indefinitely ? "Indefinite" : "Age"
      max_age_seconds = var.lock_indefinitely ? null : 30 * 24 * 60 * 60
    }
  }]
}
