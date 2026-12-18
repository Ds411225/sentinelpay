"""Teste de ponta a ponta com caos.

Sobe carga na API, derruba e reinicia workers no meio do caminho, reenvia requisições duplicadas,
injeta uma mensagem envenenada e no fim verifica as invariantes:
  - todo pagamento termina (settled ou rejected), nenhum fica parado;
  - cada pagamento aprovado tem exatamente um lançamento e todo lançamento soma zero;
  - idempotência: a mesma Idempotency-Key devolve o mesmo pagamento;
  - cada cenário de fraude teve a decisão esperada (regras ou agente de IA citando a política certa);
  - a mensagem envenenada foi para a DLQ e nada mais foi.
"""

from __future__ import annotations

import base64
import json
import os
import statistics
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
import uuid
from concurrent.futures import ThreadPoolExecutor

API = "http://localhost:8080"
RABBIT = "http://localhost:15672/api"
RABBIT_AUTH = "Basic " + base64.b64encode(b"sentinel:sentinel").decode()
failures: list[str] = []


def http(method: str, url: str, body: dict | None = None, headers: dict | None = None) -> tuple[int, dict]:
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, method=method, headers={"Content-Type": "application/json", **(headers or {})})
    try:
        with urllib.request.urlopen(req, timeout=15) as res:
            raw = res.read()
            return res.status, json.loads(raw) if raw else {}
    except urllib.error.HTTPError as e:
        raw = e.read()
        try:
            return e.code, json.loads(raw) if raw else {}
        except json.JSONDecodeError:
            return e.code, {"raw": raw.decode(errors="replace")}


def sql(query: str) -> str:
    out = subprocess.run(
        ["docker", "compose", "exec", "-T", "postgres", "psql", "-U", "postgres", "-d", "sentinelpay", "-At", "-c", query],
        check=True, capture_output=True, text=True)
    return out.stdout.strip()


def compose(*args: str) -> None:
    print(f"[caos] docker compose {' '.join(args)}", flush=True)
    subprocess.run(["docker", "compose", *args], check=True, capture_output=True)


def check(condition: bool, message: str) -> None:
    print(("  ok   " if condition else "  FALHA ") + message, flush=True)
    if not condition:
        failures.append(message)


def wait_ready() -> None:
    for url in (f"{API}/healthz", "http://localhost:8081/healthz", "http://localhost:8082/healthz"):
        for _ in range(120):
            try:
                if http("GET", url)[0] == 200:
                    break
            except OSError:
                pass
            time.sleep(1)
        else:
            sys.exit(f"serviço não respondeu: {url}")
    time.sleep(3)  # consumidores registrados


def customer(i: int) -> str:
    return f"c-{i:03d}"


def build_scenarios() -> list[dict]:
    payments = []

    def add(kind: str, cust: str, amount: float, country: str, device: str) -> None:
        payments.append({
            "kind": kind,
            "key": str(uuid.uuid4()),
            "body": {"customerId": cust, "merchantId": f"m-{len(payments) % 10:02d}", "amount": amount,
                     "currency": "BRL", "country": country, "deviceId": device},
        })

    for n in range(160):  # compra normal: país de origem, dispositivo conhecido
        i = n % 60 + 1
        add("normal", customer(i), round(80 + (n * 13) % 90 + 0.5, 2), "BR", f"dev-c-{i:03d}-a")
    travelers = [i for i in range(1, 61) if i % 3 == 0]
    locals_ = [i for i in range(1, 61) if i % 3 != 0]
    for i in travelers:  # viagem conhecida: agente aprova (FP-002)
        add("travel", customer(i), 300.0, "PT", f"dev-new-{uuid.uuid4().hex[:6]}")
    for i in locals_[:20]:  # outro país + dispositivo novo sem viagem: agente recusa (FP-001)
        add("foreign", customer(i), 300.0, "US", f"dev-new-{uuid.uuid4().hex[:6]}")
    for i in locals_[20:40]:  # padrão de teste de cartão: regras recusam (score 80)
        add("card_testing", customer(i), 12000.0, "NG", f"dev-new-{uuid.uuid4().hex[:6]}")
    for n in range(10):  # cliente sem cadastro: agente recusa (FP-006)
        add("unknown", f"ghost-{n}", 150.0, "BR", "dev-ghost")
    return payments


def main() -> int:
    wait_ready()
    scenarios = build_scenarios()
    latencies: list[float] = []
    ids: dict[str, str] = {}
    lock = threading.Lock()

    def send(p: dict) -> None:
        start = time.perf_counter()
        status, body = http("POST", f"{API}/payments", p["body"], {"Idempotency-Key": p["key"]})
        elapsed = (time.perf_counter() - start) * 1000
        with lock:
            latencies.append(elapsed)
            if status == 202:
                ids[p["key"]] = body["id"]
            else:
                failures.append(f"POST {p['kind']} retornou {status}: {body}")

    print(f"Enviando {len(scenarios)} pagamentos + 8 de velocidade, com caos no meio", flush=True)
    t0 = time.perf_counter()

    # velocidade: 8 pagamentos seguidos do mesmo cliente
    velocity = []
    for n in range(8):
        p = {"kind": "velocity", "key": str(uuid.uuid4()),
             "body": {"customerId": "c-099", "merchantId": "m-01", "amount": 99.9, "currency": "BRL", "country": "BR", "deviceId": "dev-c-099-a"}}
        send(p)
        velocity.append(p)
        time.sleep(0.4)

    def chaos() -> None:
        time.sleep(1.5)
        compose("kill", "ledger-worker")
        time.sleep(4)
        compose("start", "ledger-worker")
        time.sleep(2)
        compose("restart", "fraud-worker")

    chaos_thread = threading.Thread(target=chaos)
    chaos_thread.start()
    with ThreadPoolExecutor(max_workers=16) as pool:
        list(pool.map(send, scenarios))
    send_seconds = time.perf_counter() - t0

    # duplicatas concorrentes: mesma chave tem que devolver o mesmo pagamento
    replays = [p for p in scenarios if p["kind"] == "normal"][:40]
    dup_results: list[tuple[int, dict, dict]] = []

    def replay(p: dict) -> None:
        status, body = http("POST", f"{API}/payments", p["body"], {"Idempotency-Key": p["key"]})
        with lock:
            dup_results.append((status, body, p))

    with ThreadPoolExecutor(max_workers=16) as pool:
        list(pool.map(replay, replays * 2))
    conflict = {**replays[0]["body"], "amount": 1.0}
    conflict_status, _ = http("POST", f"{API}/payments", conflict, {"Idempotency-Key": replays[0]["key"]})

    # mensagem envenenada direto no broker
    http("POST", f"{RABBIT}/exchanges/%2F/sentinelpay/publish", {
        "properties": {"message_id": "poison-1", "type": "payment.requested", "delivery_mode": 2},
        "routing_key": "payment.requested", "payload": "{isso não é json", "payload_encoding": "string",
    }, {"Authorization": RABBIT_AUTH})

    chaos_thread.join()

    print("Aguardando todos os pagamentos terminarem...", flush=True)
    deadline = time.time() + 240
    while time.time() < deadline:
        open_count = int(sql("select count(*) from payments.payments where status in ('pending', 'approved')"))
        if open_count == 0:
            break
        time.sleep(2)
    total_seconds = time.perf_counter() - t0
    time.sleep(3)  # relays finais

    all_payments = scenarios + velocity
    print("\nInvariantes", flush=True)
    check(len(ids) == len(all_payments), f"{len(ids)}/{len(all_payments)} pagamentos aceitos (202)")
    open_left = int(sql("select count(*) from payments.payments where status in ('pending', 'approved')"))
    check(open_left == 0, f"nenhum pagamento parado (abertos: {open_left})")
    settled = int(sql("select count(*) from payments.payments where status = 'settled'"))
    journals = int(sql("select count(*) from ledger.journal"))
    check(settled == journals, f"um lançamento por pagamento liquidado ({journals} lançamentos, {settled} liquidados)")
    check(sql("select count(*) from ledger.journal j left join payments.payments p on p.id = j.payment_id where p.status <> 'settled'") == "0",
          "nenhum lançamento para pagamento recusado")
    unbalanced = sql("select count(*) from (select journal_id from ledger.postings group by journal_id having sum(amount) <> 0) x")
    check(unbalanced == "0", "todo lançamento soma zero (partidas dobradas)")
    check(sql("select coalesce(sum(balance), 0) from ledger.accounts") in ("0", "0.00"), "soma de todos os saldos = 0")
    check(sql("select count(*) from ledger.postings") == str(journals * 3), "3 partidas por lançamento")
    check(int(sql("select count(*) from payments.payments")) == len(all_payments), "duplicatas não criaram pagamentos extras")
    check(all(s == 200 and b.get("id") == ids.get(p["key"]) for s, b, p in dup_results),
          f"{len(dup_results)} reenvios concorrentes devolveram o mesmo pagamento")
    check(conflict_status == 409, "mesma Idempotency-Key com outro valor = 409")

    print("\nDecisões por cenário", flush=True)
    expected = {
        "normal": ("settled", "rules"),
        "travel": ("settled", "ai-agent"),
        "foreign": ("rejected", "ai-agent"),
        "card_testing": ("rejected", "rules"),
        "unknown": ("rejected", "ai-agent"),
    }
    rows = sql("select p.idempotency_key, p.status, coalesce(p.decided_by, ''), coalesce(array_to_string(d.policy_refs, ','), '') "
               "from payments.payments p left join fraud.decisions d on d.payment_id = p.id")
    by_key = {k: (s, by, refs) for k, s, by, refs in (line.split("|") for line in rows.splitlines())}
    refs_expected = {"travel": "FP-002", "foreign": "FP-001", "unknown": "FP-006"}
    for kind, (status, decider) in expected.items():
        items = [p for p in scenarios if p["kind"] == kind]
        got = [by_key.get(p["key"], ("?", "?", "")) for p in items]
        ok = sum(1 for s, by, _ in got if s == status and by.startswith(decider))
        check(ok == len(items), f"{kind}: {ok}/{len(items)} {status} por {decider}")
        if kind in refs_expected:
            cited = sum(1 for _, _, refs in got if refs == refs_expected[kind])
            check(cited == len(items), f"{kind}: {cited}/{len(items)} citam {refs_expected[kind]}")
    vel = [by_key.get(p["key"], ("?", "?", "")) for p in velocity]
    vel_rejected = sum(1 for s, _, refs in vel if s == "rejected" and refs == "FP-003")
    check(vel_rejected >= 1, f"velocidade: {vel_rejected}/8 recusados pelo agente citando FP-003")

    print("\nFilas", flush=True)
    _, queues = http("GET", f"{RABBIT}/queues/%2F?columns=name,messages", headers={"Authorization": RABBIT_AUTH})
    depth = {q["name"]: q.get("messages", 0) for q in queues} if isinstance(queues, list) else {}
    check(depth.get("fraud.payment-requested.dlq") == 1, "mensagem envenenada na DLQ de fraude")
    others = {k: v for k, v in depth.items() if k.endswith(".dlq") and k != "fraud.payment-requested.dlq" and v}
    check(not others, f"nenhuma outra mensagem em DLQ {others or ''}")

    fraud_stats = http("GET", "http://localhost:8081/stats")[1]
    ledger_stats = http("GET", "http://localhost:8082/stats")[1]
    agent = sql("select count(*), coalesce(round(avg(tool_calls), 1), 0), coalesce(sum(input_tokens + output_tokens), 0), "
                "coalesce(percentile_cont(0.95) within group (order by latency_ms)::int, 0) "
                "from fraud.decisions where decided_by like 'ai-agent%'").split("|")
    breakdown = sql("select split_part(decided_by, ':', 1) || ' / ' || outcome, count(*) from fraud.decisions group by 1 order by 1")

    lat = sorted(latencies)
    p95 = lat[int(len(lat) * 0.95) - 1] if lat else 0
    summary = [
        "## E2E com caos: SentinelPay",
        "",
        f"- **{len(all_payments)} pagamentos** + {len(dup_results)} reenvios duplicados + 1 mensagem envenenada",
        f"- Caos: `kill` no ledger-worker e `restart` no fraud-worker durante a carga; "
        f"{ledger_stats.get('injectedFailures', 0)} falhas transitórias injetadas no ledger (estado após o reinício)",
        f"- API: p50 **{statistics.median(lat):.0f} ms**, p95 **{p95:.0f} ms**; envio em {send_seconds:.1f}s; tudo liquidado em **{total_seconds:.1f}s**",
        f"- Agente de IA: **{agent[0]} casos**, {agent[1]} chamadas de ferramenta MCP em média, {agent[2]} tokens, p95 {agent[3]} ms",
        f"- Duplicatas ignoradas: fraude {fraud_stats.get('duplicatesIgnored', 0)}, ledger {ledger_stats.get('duplicatesIgnored', 0)}",
        "",
        "| Decisão | Qtde |",
        "|---|---|",
        *[f"| {line.split('|')[0]} | {line.split('|')[1]} |" for line in breakdown.splitlines()],
        "",
        f"**Invariantes: {'todas OK' if not failures else str(len(failures)) + ' falhas'}**",
    ]
    text = "\n".join(summary)
    print("\n" + text)
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as fh:
            fh.write(text + "\n")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
