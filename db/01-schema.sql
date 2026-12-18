-- Um banco, um schema por serviço (cada serviço só escreve no seu)
create schema if not exists messaging;
create schema if not exists payments;
create schema if not exists fraud;
create schema if not exists ledger;

create table messaging.outbox (
  id           bigserial primary key,
  source       text        not null,
  message_id   uuid        not null unique,
  type         text        not null,
  payload      jsonb       not null,
  created_at   timestamptz not null default now(),
  published_at timestamptz
);
create index outbox_pending on messaging.outbox (source, id) where published_at is null;

create table messaging.inbox (
  consumer     text        not null,
  message_id   text        not null,
  processed_at timestamptz not null default now(),
  primary key (consumer, message_id)
);

create table payments.payments (
  id              uuid primary key,
  idempotency_key text           not null unique,
  customer_id     text           not null,
  merchant_id     text           not null,
  amount          numeric(18, 2) not null check (amount > 0),
  currency        char(3)        not null,
  country         char(2)        not null,
  device_id       text           not null,
  status          text           not null check (status in ('pending', 'approved', 'rejected', 'settled')),
  risk_score      int,
  decided_by      text,
  reason          text,
  created_at      timestamptz    not null default now(),
  updated_at      timestamptz    not null default now()
);
create index payments_status on payments.payments (status);

create table fraud.customer_profile (
  customer_id      text primary key,
  home_country     char(2)        not null,
  avg_ticket       numeric(18, 2) not null,
  account_age_days int            not null,
  known_devices    text[]         not null,
  travel_countries text[]         not null default '{}'
);

create table fraud.history (
  payment_id  uuid primary key,
  customer_id text           not null,
  amount      numeric(18, 2) not null,
  created_at  timestamptz    not null default now()
);
create index history_customer on fraud.history (customer_id, created_at);

create table fraud.decisions (
  payment_id    uuid primary key,
  score         int    not null,
  band          text   not null,
  outcome       text   not null check (outcome in ('approve', 'reject')),
  decided_by    text   not null,
  rationale     text   not null,
  policy_refs   text[] not null,
  signals       text[] not null,
  agent_steps   int    not null,
  tool_calls    int    not null,
  input_tokens  int    not null,
  output_tokens int    not null,
  latency_ms    int    not null,
  created_at    timestamptz not null default now()
);

create table ledger.journal (
  id         uuid primary key,
  payment_id uuid        not null unique,
  created_at timestamptz not null default now()
);

create table ledger.postings (
  id         bigserial primary key,
  journal_id uuid           not null references ledger.journal (id),
  account_id text           not null,
  amount     numeric(18, 2) not null
);
create index postings_journal on ledger.postings (journal_id);

create table ledger.accounts (
  id         text primary key,
  balance    numeric(18, 2) not null default 0,
  updated_at timestamptz    not null default now()
);
