variable "region" {
  type    = string
  default = "sa-east-1"
}

variable "name" {
  type    = string
  default = "sentinelpay"
}

variable "vpc_cidr" {
  type    = string
  default = "10.40.0.0/16"
}

variable "image_tag" {
  type        = string
  description = "Tag das imagens no ECR (o SHA do commit no pipeline)"
  default     = "latest"
}

variable "bedrock_model_id" {
  type        = string
  description = "Modelo do Amazon Bedrock usado pelo agente antifraude"
  default     = "anthropic.claude-3-5-haiku-20241022-v1:0"
}

variable "multi_az" {
  type    = bool
  default = true
}

variable "services" {
  description = "Serviços no ECS Fargate"
  type = map(object({
    cpu     = number
    memory  = number
    desired = number
    public  = bool
  }))
  default = {
    payments-api  = { cpu = 512, memory = 1024, desired = 2, public = true }
    fraud-worker  = { cpu = 512, memory = 1024, desired = 2, public = false }
    ledger-worker = { cpu = 256, memory = 512, desired = 2, public = false }
    fraud-mcp     = { cpu = 256, memory = 512, desired = 2, public = false }
  }
}

variable "certificate_arn" {
  type        = string
  description = "Certificado ACM do endpoint público"
}

variable "llm_base_url" {
  type        = string
  description = "Endpoint compatível com Chat Completions na frente do Bedrock (ex.: Bedrock Access Gateway). Vazio = modelo roteirizado"
  default     = ""
}
