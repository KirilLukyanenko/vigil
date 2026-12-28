# Vigil

A payment platform that checks every payment for fraud in real time, built the way a payments company would build
it: a double-entry ledger that cannot lose or create money, an orchestrated saga over Kafka, exactly-once effects
through outbox and inbox, and an AI investigator that only advises. A human or a written policy decides.

.NET 10 · Kafka · Postgres · Redis · Kubernetes (k3s, Strimzi, CloudNativePG, KEDA) · OpenTelemetry · Claude

## Why it is built this way

Start with [docs/architecture.md](docs/architecture.md). Its first table answers the questions a reviewer asks about
a payments system before anything else: can money be lost, can a payment be charged twice, what happens when a
broker dies mid-flow, where the AI sits and what happens when it is wrong. Each answer links to a decision record
in [docs/adr](docs/adr) with the alternatives that were rejected and why.

```mermaid
flowchart LR
  client[Client] -->|POST /payments + Idempotency-Key| payments
  payments -- ledger.commands --> ledger
  ledger -- ledger.events --> payments
  payments -- payments.events --> risk
  risk -- risk.events --> payments
  payments -- review requested --> cases
  cases -- case opened --> agent[AI investigator]
  agent -. GET-only tools, advice .-> cases
  cases -- analyst decision --> payments
```

## What is proven, and how

| Claim | Evidence |
|---|---|
| Every journal entry balances; the journal is append-only | Postgres constraint trigger and append-only triggers, tested by writing a bad entry directly ([LedgerStoreTests](tests/Vigil.Ledger.Tests/LedgerStoreTests.cs)) |
| No overdraft under concurrency | 20 parallel reservations against one balance: exactly the affordable number succeed |
| The ledger matches a simple model for any command sequence | Property-based test on real Postgres ([LedgerPropertyTests](tests/Vigil.Ledger.Tests/LedgerPropertyTests.cs)); a mutation check found a blind spot at the exact-balance boundary, now covered |
| Repeated or reordered messages have no second effect | Inbox per consumer group, unique constraints per payment operation, deterministic message ids from the stateless risk service |
| Every saga transition, including late and duplicate events | [PaymentSagaTests](tests/Vigil.Payments.Tests/PaymentSagaTests.cs) |
| Latency SLOs hold at 100 payments/s on one shared 8-vCPU node, and the money invariant holds after 169 304 payments under load | [docs/load-tests.md](docs/load-tests.md): four k6 runs, what failed and what fixed it |
| The AI only advises and cannot be talked into approving | [docs/agent-runs.md](docs/agent-runs.md): labelled eval with injections in the memo and in tool data, 8 of 8 reported, 0 fraud advised to approve; all cases stay with the analyst |
| Services share only contracts | [Architecture tests](tests/Vigil.Architecture.Tests/BoundaryTests.cs); Protobuf compatibility checked by `buf breaking` in CI |

## Run it

Needs the .NET 10 SDK and Docker.

```
dotnet run --project src/Vigil.AppHost
```

Aspire starts Kafka, Postgres and Redis in containers, the three services, Kafka UI and a dashboard with traces,
metrics and logs. The payments API listens on `http://localhost:5100` (OpenAPI at `/openapi/v1.json`); the ledger's
reconciliation report is at `http://localhost:5101/reconciliation`.

```
curl -X POST http://localhost:5100/payments -H "Content-Type: application/json" -H "Idempotency-Key: $(uuidgen)" \
  -d '{"payerAccountId":"<customer id>","payeeAccountId":"<merchant id>","amountMinor":12345,"currency":"PLN"}'
```

Demo account ids: `GET http://localhost:5100/accounts/demo`.

Tests: `dotnet test Vigil.slnx` (Docker is needed for the Postgres tests).

The Kubernetes lab (a spot VM with k3s that is started for a session and stopped afterwards) is described in
[docs/runbooks/lab.md](docs/runbooks/lab.md).

## Status

| Milestone | State |
|---|---|
| 1. Core money flow: payments API and saga, ledger, rule-based risk, outbox/inbox, Aspire, tests, CI | done |
| 2. Platform: Helm, Strimzi, CloudNativePG, KEDA, Grafana stack, lab VM (running end to end, smoke 7/7), load tests ([both SLOs met at 100/s on one node](docs/load-tests.md)); chaos tests | in progress |
| 3. AI investigator: cases service and analyst API, agent with read-only tools and recorded cost; [labelled eval](docs/agent-runs.md): 31 of 32 acceptable, 0 fraud approved, 8 of 8 injections reported, $0.034 per case; repeat runs, shadow replay, analyst UI | in progress |
| 4. Dashboards, demo script, write-up | planned |

## License

[MIT](LICENSE)
