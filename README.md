# SentinelPay: pagamentos orientados a eventos com agente de IA antifraude

[![ci](https://github.com/Ds411225/sentinelpay/actions/workflows/ci.yml/badge.svg)](https://github.com/Ds411225/sentinelpay/actions/workflows/ci.yml)

Plataforma de pagamentos em **C# / .NET 9** com **RabbitMQ**, **PostgreSQL** e **AWS**, onde um **agente de IA** com **RAG** e ferramentas via **MCP** analisa os casos de fraude que as regras não resolvem sozinhas. O foco é o que importa no mercado financeiro: **nenhum pagamento perdido, nenhum lançamento em dobro e toda decisão explicável**.

## Arquitetura

```mermaid
flowchart LR
  C[Cliente] -->|POST /payments<br/>Idempotency-Key| API[Payments API]
  API -->|tx: pagamento + outbox| PG[(PostgreSQL)]
  API -. relay .-> MQ{{RabbitMQ<br/>exchange sentinelpay}}
  MQ -->|payment.requested| FW[Fraud Worker]
  FW -->|regras: risco baixo/alto| FW
  FW -->|risco médio| AG[Agente de IA]
  AG -->|tools/call via MCP| MCP[Fraud MCP Server]
  MCP --> PG
  MCP --> RAG[RAG: BM25 + vetorial + rerank<br/>políticas FP-001..008]
  FW -->|approved / rejected| MQ
  MQ -->|payment.approved| LW[Ledger Worker]
  LW -->|partidas dobradas| PG
  LW -->|payment.settled| MQ
  MQ -->|status| API
```

| Serviço | Papel |
|---|---|
| **payments-api** | Recebe o pagamento com `Idempotency-Key`, grava pagamento + evento na mesma transação (**Transactional Outbox**) e projeta o status a partir dos eventos |
| **fraud-worker** | Regras resolvem risco baixo e alto. A faixa intermediária vai para o **agente de IA**; se o agente falhar, cai para regra conservadora (o pagamento nunca para) |
| **fraud-mcp** | Servidor **MCP** (JSON-RPC 2.0, Streamable HTTP, autenticado) com 3 ferramentas: perfil do cliente, atividade recente e **busca nas políticas (RAG)** |
| **ledger-worker** | Lançamento contábil em **partidas dobradas**: cliente, lojista e receita de taxa, sempre somando zero |

## Garantias de sistemas distribuídos

- **Outbox + publisher confirms**: evento só sai depois de gravado; relay com `FOR UPDATE SKIP LOCKED` permite várias réplicas.
- **Inbox (idempotência no consumidor)** + `unique(payment_id)` no diário: entrega at-least-once vira efeito exactly-once.
- **Retry com atraso e DLQ**: fila `.retry` com TTL, 3 tentativas; erro permanente (payload inválido) vai direto para a `.dlq`.
- **Filas quorum**, ordem estável de contas para evitar deadlock, status que só avança (`pending → approved → settled` ou `rejected`).

## Agente de IA (Agents, RAG, LLM, MCP)

- Loop de **tool calling**: o agente descobre as ferramentas pelo MCP (`tools/list`) e chama `get_customer_profile`, `get_recent_activity` e `search_fraud_policy`.
- **RAG híbrido** sem dependência externa: BM25 + embeddings por feature hashing, fusão por RRF e rerank por cobertura da consulta.
- **Guardrails**: limite de passos, timeout, saída em JSON validado e **citação obrigatória de política realmente recuperada** (se o modelo inventar `FP-999`, a decisão é rejeitada).
- **LGPD**: o caso vai para o modelo só com identificadores e sinais, sem dados pessoais.
- **LLM plugável**: qualquer endpoint compatível com Chat Completions (`LLM_BASE_URL`, ex.: gateway para Amazon Bedrock). No CI roda um modelo roteirizado determinístico que segue o mesmo protocolo de tool calling, para o teste ser reproduzível e sem custo.

## CI

| Job | O que prova |
|---|---|
| **Build + testes** | Regras de risco, partidas dobradas, ranking do RAG, agente (aprovação, recusa, guardrail anti-alucinação, loop infinito) e protocolo MCP |
| **E2E com caos** | Sobe RabbitMQ, Postgres e os 4 serviços; envia ~250 pagamentos em 16 threads, **mata o ledger-worker e reinicia o fraud-worker no meio da carga**, injeta falhas transitórias, reenvia duplicatas, publica uma mensagem envenenada e confere as invariantes |
| **Terraform AWS** | `fmt` + `validate` da infraestrutura |
| **Imagem + Trivy** | Container não-root sem CVE HIGH/CRITICAL corrigível |

Invariantes verificadas no E2E: todo pagamento termina; um lançamento por pagamento liquidado; todo lançamento soma zero; saldo global zero; duplicatas devolvem o mesmo pagamento; cada cenário de fraude teve a decisão e a política esperadas; só a mensagem envenenada vai para a DLQ.

## AWS (infra/aws)

ECS Fargate (ARM64) em subnets privadas, ALB com TLS 1.3, **Amazon MQ for RabbitMQ** em cluster multi-AZ, **RDS PostgreSQL** multi-AZ com senha gerenciada pelo Secrets Manager, Cloud Map para descoberta interna, ECR com scan, CloudWatch Logs, circuit breaker com rollback no deploy e **uma IAM role por serviço**: só o fraud-worker pode invocar o **Amazon Bedrock**.

## Rodando local

```bash
docker compose up -d --build
python3 scripts/e2e.py            # carga + caos + invariantes
curl -X POST localhost:8080/payments -H 'Content-Type: application/json' -H 'Idempotency-Key: 123' \
  -d '{"customerId":"c-003","merchantId":"m-01","amount":300,"currency":"BRL","country":"PT","deviceId":"novo"}'
```

RabbitMQ em http://localhost:15672 (sentinel / sentinel). Para usar um LLM real, defina `LLM_BASE_URL`, `LLM_MODEL` e `LLM_API_KEY` no fraud-worker.

Licença MIT. Dados e políticas são fictícios.
