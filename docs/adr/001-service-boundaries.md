# ADR-001: Service boundaries

Status: accepted (2026-11-24)

## Context
Microservices built for a CV are a known anti-pattern; every split must pay for itself.

## Decision
Five product deployables (payments, ledger, risk, cases, agent) plus a simulator. A split exists only where two of
these differ: consistency needs, latency budget, failure mode, scaling driver, or trust level.

- Ledger is alone because it is the system of record and must not share a failure domain with anything optional.
- Risk is alone because it is on the hot path with its own latency budget and scales with traffic.
- Agent is alone because model calls are slow, cost money per call, and produce untrusted output.
- Cases holds the human workflow and audit trail, which change at a different pace than payment code.

## Consequences
More moving parts than a modular monolith, so the platform work (milestone 2) is part of the project, not an
afterthought. A modular monolith would be the right call for a small team shipping a first product; this record
says so on purpose.
