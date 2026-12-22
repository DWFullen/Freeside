output "bucket" {
  description = "The builds bucket name (Artifacts:R2:Bucket)."
  value       = cloudflare_r2_bucket.builds.name
}

output "s3_endpoint" {
  description = "The account's S3 endpoint (Artifacts:R2:Endpoint)."
  value       = "https://${var.cloudflare_account_id}.r2.cloudflarestorage.com"
}
