# Vigil architecture

Vigil is a payment platform that checks every payment for fraud in real time. Payments in the grey zone go to an
AI investigator that gathers evidence and proposes a decision with reasons; a human analyst (or a written policy)
makes the call. The AI never moves money.

This document is the source of truth. Decisions and their trade-offs are in [`adr/`](adr/). If code and this
document disagree, that is a bug in one of them.

## 1. What a reviewing architect checks first

A payments system is judged on a few questions before anything else. Each one has a concrete answer here.

| Question | Answer in Vigil | Where |
|---|---|---|
| Can money be lost or created? | Double-entry ledger: every journal entry balances to zero per currency, checked in code and by a database constraint trigger. A reconciliation job re-checks the invariant continuously and exports it as a metric. | [ADR-002](adr/002-double-entry-ledger.md) |
| Can a payment be charged twice? | Idempotency keys on the API (same key + same body = same response; same key + different body = 422). Every consumer is idempotent through an inbox table written in the same transaction as its effects. | [ADR-003](adr/003-outbox-inbox.md) |
| What if Kafka, a service or the database dies mid-flow? | State changes and outgoing messages commit in one database transaction (transactional outbox). Offsets are committed only after that transaction. A crash replays messages; the inbox drops duplicates. Chaos tests kill brokers and pods under load and assert the reconciliation invariant. | [ADR-003](adr/003-outbox-inbox.md), [ADR-011](adr/011-testing-strategy.md) |
| Ordering and concurrency on one account? | All messages about a payment are keyed by the payer account, so one account lives on one partition and has a single writer. Optimistic version checks stay as a second guard. | [ADR-004](adr/004-partitioning.md) |
| Where is the flow's state? Who handles timeouts? | An orchestrated saga in the Payments service with a persisted state machine and explicit deadlines. No hidden choreography. | [ADR-005](adr/005-orchestrated-saga.md) |
| Is the AI on the critical path? What if it is down, slow, wrong or attacked? | No. Scoring is deterministic and fast. Only the review band (a few percent of traffic) reaches the agent, asynchronously. The agent has read-only tools, returns schema-validated output, and everything it saw and said is logged with model and prompt versions. If the agent is unavailable, cases wait for a human; the review deadline releases the funds. | [ADR-006](adr/006-ai-off-critical-path.md) |
| How do contracts evolve without breaking consumers? | Protobuf contracts in one folder, compatibility enforced in CI with `buf breaking`. Versioned topics for breaking changes. | [ADR-007](adr/007-event-contracts.md) |
| Can I see one payment end to end? | W3C trace context travels in Kafka headers; one trace covers the API call, every hop and the agent's model calls, with token cost as span attributes. | [§6](#6-observability-and-slos) |
| Is it over-engineered? | Five deployables, each with a reason to exist (§3). No service mesh, no event-sourcing framework, no custom operators. Non-goals are written down (§8). | [ADR-001](adr/001-service-boundaries.md) |
| Can it be run and reproduced cheaply? | Local: one command with .NET Aspire. Lab: a spot VM with k3s that is created and destroyed by script, so it costs nothing when idle. | [ADR-009](adr/009-platform.md) |

## 2. Context

```mermaid
flowchart LR
  client[Client apps / simulator] -->|REST, idempotency key| vigil[(Vigil)]
  analyst[Fraud analyst] -->|review UI| vigil
  vigil -->|Messages API| llm[Claude]
  vigil -->|OTLP| obs[Grafana stack]
```

All customers, merchants and fraud are synthetic. The simulator knows which payments are fraudulent, which gives
ground truth for measuring rules, the model and the agent (precision, recall, cost per decision).

## 3. Containers

| Deployable | Responsibility | Why it is separate | Store |
|---|---|---|---|
| `payments` | Public API, idempotency, payment lifecycle saga | Owns the customer-facing contract and the flow | Postgres `payments` |
| `ledger` | Accounts, holds, double-entry postings, balances | System of record for money; strictest consistency; must never depend on AI or risk | Postgres `ledger` |
| `risk` | Real-time scoring: rules + velocity features (+ ML model later) | Hot path with its own latency budget and scaling | Redis (features) |
| `cases` | Review queue, analyst decisions, audit trail, stored AI advice | Human workflow and audit have their own lifecycle | Postgres `cases` |
| `agent` | Investigates cases with Claude, proposes a decision | Different cost and failure profile; isolates untrusted model output from everything else | none (stateless) |
| `simulator` | Synthetic traffic with labelled fraud patterns | Test tool, not part of the product | none |

```mermaid
flowchart LR
  api[payments] -- payments.events --> risk
  api -- ledger.commands --> ledger
  ledger -- ledger.events --> api
  risk -- risk.events --> api
  api -- payments.events: ReviewRequested --> cases
  cases -- cases.events: CaseOpened --> agent
  agent -- GET-only tools --> cases & payments
  agent -- agent.events: Recommendation --> cases
  cases -- cases.events: CaseResolved --> api
```

## 4. Payment flow

```mermaid
stateDiagram-v2
  [*] --> Initiated: POST /payments
  Initiated --> Rejected: FundsReservationFailed
  Initiated --> Reserved: FundsReserved
  Initiated --> Scored: RiskAssessed
  Reserved --> Deciding: RiskAssessed
  Scored --> Deciding: FundsReserved
  Deciding --> Capturing: band = approve
  Deciding --> Releasing: band = decline
  Deciding --> InReview: band = review
  InReview --> Capturing: CaseResolved(approve)
  InReview --> Releasing: CaseResolved(decline) or review deadline
  Capturing --> Completed: FundsCaptured
  Releasing --> Rejected: FundsReleased
```

`Reserved`, `Scored` and `Deciding` are one persisted record with two flags (funds reserved, risk band); the
diagram splits them for readability. Every transition is one database transaction: inbox row, state update,
outbox rows.

Reserve before deciding: funds are held the moment a payment is accepted, so a payment cannot be approved for money
that is gone by the time the decision lands. Release on timeout is the conservative default for a review that
nobody finished.

## 5. Messaging

| Topic | Key | Producers → consumers | Messages |
|---|---|---|---|
| `payments.events.v1` | payer account | payments → risk, cases | PaymentInitiated, PaymentReviewRequested, PaymentCompleted, PaymentRejected |
| `ledger.commands.v1` | account | payments → ledger | ReserveFunds, CaptureFunds, ReleaseFunds |
| `ledger.events.v1` | account | ledger → payments | FundsReserved, FundsReservationFailed, FundsCaptured, FundsReleased |
| `risk.events.v1` | payer account | risk → payments | RiskAssessed |
| `cases.events.v1` | payer account | cases → payments, agent | CaseOpened, CaseResolved |
| `agent.events.v1` | payer account | agent → cases (group `cases-agent`) | RecommendationMade |

- 12 partitions per topic, replication factor 3 in the lab cluster, `min.insync.replicas=2`, producers with
  `acks=all` and idempotence on.
- Envelope in headers, CloudEvents style: `ce_id`, `ce_type`, `ce_source`, `ce_time`, `traceparent`,
  `correlation_id`. The value is the Protobuf payload named by `ce_type`.
- Consumers: manual offset commit after the handler's transaction commits; cooperative-sticky rebalancing.
- Failures: a handler that throws is retried in place with backoff a few times, then the message goes to
  `<topic>.<group>.dlq` with the error in headers. Retrying in place keeps per-account order, which matters more
  here than head-of-line blocking on one partition. DLQ depth is alerted on.

## 6. Observability and SLOs

OpenTelemetry for traces, metrics and logs → OTel Collector → Tempo, Prometheus, Loki, Grafana.

| SLO | Target |
|---|---|
| `POST /payments` latency | p99 < 150 ms at 300 requests/s on the lab VM |
| Time to decision (non-review payments) | p99 < 2 s from accept to Completed/Rejected |
| Money invariant | 0 unbalanced entries, 0 duplicate postings, 0 payments without a final ledger state after 5 min (reconciliation) |
| Agent | p95 < 30 s per case; cost per case reported; no decision applied without human or policy |

Business metrics next to technical ones: approval, review and decline rates; fraud caught and missed (against the
simulator's labels); analyst agreement with the agent.

## 7. Security

- API clients authenticate with JWT (client credentials); the analyst UI with OIDC. Scopes separate creating
  payments from deciding cases.
- Kubernetes NetworkPolicies: each service can reach only its own database and Kafka; only `agent` has egress to
  the model API.
- Secrets come from GCP Secret Manager at deploy time; none in the repo (gitleaks pre-commit hook and CI scan).
- Supply chain: images built in CI, SBOM generated and images signed (cosign); deploys pin image digests.
- The agent treats payment fields (memo, merchant name) as untrusted data. Prompt-injection cases are part of the
  eval set ([ADR-006](adr/006-ai-off-critical-path.md)).

## 8. Non-goals

Real card networks or PCI scope, multi-region, multi-currency FX, a service mesh, event sourcing outside the
ledger's append-only journal, a generic workflow engine. Each would add cost without changing what the project
demonstrates.

## 9. Repository layout

```
contracts/          Protobuf contracts (buf lint + buf breaking in CI)
src/
  Vigil.ServiceDefaults   OpenTelemetry, health checks, resilience defaults
  Vigil.Messaging         Kafka producer/consumer host, envelope, outbox relay, inbox, DLQ
  Vigil.Payments          API + saga
  Vigil.Ledger            ledger
  Vigil.Risk              scoring
  Vigil.Cases, Vigil.Agent, Vigil.Simulator   (milestone 3)
  Vigil.AppHost           .NET Aspire: the whole system locally with one command
tests/              unit, property-based, integration (Testcontainers), architecture tests
deploy/             Helm charts, platform manifests, lab VM scripts
loadtest/           k6 scenarios
docs/               this document, ADRs, runbooks
```

## 10. Runtime conventions

Every service: HTTP on port 8080; `/health/live` and `/health/ready`; OTLP export to
`OTEL_EXPORTER_OTLP_ENDPOINT`; configuration from environment:

| Variable | Used by |
|---|---|
| `ConnectionStrings__kafka` | all |
| `ConnectionStrings__paymentsdb` / `ledgerdb` / `casesdb` | the owning service |
| `ConnectionStrings__redis` | risk |
| `Anthropic__ApiKey` (secret) | agent |

Each service applies its own SQL migrations at startup under a Postgres advisory lock, so several replicas can
start at once.

## 11. Milestones

1. **Core money flow** — payments API, saga, ledger, rule-based risk, outbox/inbox, Aspire, tests, CI.
2. **Platform** — Helm, Strimzi, CloudNativePG, KEDA autoscaling on consumer lag, Argo CD, Grafana stack, lab VM
   scripts, k6 load test, chaos tests with the reconciliation check.
3. **AI investigator** — cases service, read-only tools, agent, analyst UI, simulator with labelled fraud, evals,
   shadow replay of a new prompt or model against recorded cases.
4. **Show** — dashboards, demo script, write-up, short video.
