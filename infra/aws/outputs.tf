output "api_url" {
  description = "Endpoint público da Payments API (atrás do ALB)"
  value       = "https://${aws_lb.api.dns_name}"
}

output "ecr_repositories" {
  value = { for k, r in aws_ecr_repository.service : k => r.repository_url }
}

output "rabbitmq_console" {
  value = aws_mq_broker.rabbit.instances[0].console_url
}

output "postgres_endpoint" {
  value = aws_db_instance.postgres.address
}
