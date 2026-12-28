# ADR-011: Testing strategy

Status: accepted (2026-11-24)

| Layer | What | Tool |
|---|---|---|
| Domain | Saga transitions, ledger rules, risk rules | xUnit |
| Properties | Any sequence of reserve, capture and release keeps every entry balanced and no balance below zero | CsCheck |
| Integration | Each service against real Postgres and Kafka; the end-to-end payment flow; duplicate and replayed messages | Testcontainers |
| Architecture | Services do not reference each other; only contracts and shared infrastructure are shared | NetArchTest |
| Contracts | No breaking Protobuf changes | buf breaking |
| Load | Throughput and latency against the SLOs | k6 |
| Chaos | Kill brokers, pods and the database primary under load | Chaos Mesh |
| AI | Agent decisions against labelled cases, injection cases, cost and latency | eval harness |

The oracle for load and chaos tests is the reconciliation check: after the run, every accepted payment has reached
a final state, every journal entry balances, and no payment was captured twice. It is the full check
(`GET /reconciliation`, `ReconciliationReport.RunAsync`), which reads the whole journal, not the periodic incremental
one (ADR-012).
