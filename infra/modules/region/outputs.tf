output "database_endpoint" {
  value = aws_db_instance.primary.address
}

output "bucket_names" {
  value = { for k, b in aws_s3_bucket.this : k => b.bucket }
}

output "kms_key_arn" {
  value = aws_kms_key.data.arn
}

output "load_balancer_dns_name" {
  value = aws_lb.this.dns_name
}

output "queue_url" {
  value = aws_sqs_queue.jobs.url
}

output "residency_zone" {
  value = var.residency_zone
}

output "aws_region" {
  value = var.aws_region
}
