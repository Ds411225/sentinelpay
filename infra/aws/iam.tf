data "aws_iam_policy_document" "ecs_assume" {
  statement {
    actions = ["sts:AssumeRole"]

    principals {
      type        = "Service"
      identifiers = ["ecs-tasks.amazonaws.com"]
    }
  }
}

resource "aws_iam_role" "execution" {
  name               = "${var.name}-execution"
  assume_role_policy = data.aws_iam_policy_document.ecs_assume.json
}

resource "aws_iam_role_policy_attachment" "execution" {
  role       = aws_iam_role.execution.name
  policy_arn = "arn:aws:iam::aws:policy/service-role/AmazonECSTaskExecutionRolePolicy"
}

data "aws_iam_policy_document" "read_secrets" {
  statement {
    actions   = ["secretsmanager:GetSecretValue"]
    resources = [for s in aws_secretsmanager_secret.app : s.arn]
  }
}

resource "aws_iam_role_policy" "execution_secrets" {
  name   = "read-app-secrets"
  role   = aws_iam_role.execution.id
  policy = data.aws_iam_policy_document.read_secrets.json
}

# Uma role por serviço (menor privilégio). Só o fraud-worker pode chamar o Bedrock.
resource "aws_iam_role" "task" {
  for_each = var.services

  name               = "${var.name}-${each.key}"
  assume_role_policy = data.aws_iam_policy_document.ecs_assume.json
}

data "aws_iam_policy_document" "bedrock" {
  statement {
    actions = ["bedrock:InvokeModel", "bedrock:InvokeModelWithResponseStream", "bedrock:CallWithBearerToken"]
    resources = [
      "arn:aws:bedrock:${var.region}::foundation-model/${var.bedrock_model_id}",
      "arn:aws:bedrock:${var.region}:${data.aws_caller_identity.current.account_id}:inference-profile/*",
    ]
  }
}

resource "aws_iam_role_policy" "fraud_bedrock" {
  name   = "invoke-bedrock"
  role   = aws_iam_role.task["fraud-worker"].id
  policy = data.aws_iam_policy_document.bedrock.json
}

resource "random_password" "mcp_token" {
  length  = 48
  special = false
}

resource "aws_secretsmanager_secret" "app" {
  for_each = toset(["pg-connection", "rabbit-uri", "mcp-token"])

  name = "${var.name}/${each.key}"
}

resource "aws_secretsmanager_secret_version" "mcp_token" {
  secret_id     = aws_secretsmanager_secret.app["mcp-token"].id
  secret_string = random_password.mcp_token.result
}

resource "aws_secretsmanager_secret_version" "rabbit_uri" {
  secret_id     = aws_secretsmanager_secret.app["rabbit-uri"].id
  secret_string = "amqps://sentinel:${random_password.mq.result}@${trimprefix(aws_mq_broker.rabbit.instances[0].endpoints[0], "amqps://")}"
}
