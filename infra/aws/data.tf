resource "aws_db_subnet_group" "main" {
  name       = var.name
  subnet_ids = aws_subnet.private[*].id
}

resource "aws_db_instance" "postgres" {
  identifier                    = var.name
  engine                        = "postgres"
  engine_version                = "17"
  instance_class                = "db.t4g.medium"
  allocated_storage             = 50
  storage_encrypted             = true
  db_name                       = "sentinelpay"
  username                      = "sentinel"
  manage_master_user_password   = true
  multi_az                      = var.multi_az
  db_subnet_group_name          = aws_db_subnet_group.main.name
  vpc_security_group_ids        = [aws_security_group.data.id]
  backup_retention_period       = 7
  deletion_protection           = true
  performance_insights_enabled  = true
  skip_final_snapshot           = false
  final_snapshot_identifier     = "${var.name}-final"

  iam_database_authentication_enabled = true
}

resource "random_password" "mq" {
  length  = 32
  special = false
}

resource "aws_secretsmanager_secret" "mq" {
  name = "${var.name}/rabbitmq"
}

resource "aws_secretsmanager_secret_version" "mq" {
  secret_id = aws_secretsmanager_secret.mq.id
  secret_string = jsonencode({
    username = "sentinel"
    password = random_password.mq.result
  })
}

# Amazon MQ for RabbitMQ: cluster de 3 nós em multi-AZ, só acessível pela VPC
resource "aws_mq_broker" "rabbit" {
  broker_name                = var.name
  engine_type                = "RabbitMQ"
  engine_version             = "3.13"
  host_instance_type         = "mq.m5.large"
  deployment_mode            = var.multi_az ? "CLUSTER_MULTI_AZ" : "SINGLE_INSTANCE"
  publicly_accessible        = false
  auto_minor_version_upgrade = true
  subnet_ids                 = var.multi_az ? aws_subnet.private[*].id : [aws_subnet.private[0].id]
  security_groups            = [aws_security_group.data.id]

  user {
    username = "sentinel"
    password = random_password.mq.result
  }

  logs {
    general = true
  }
}
