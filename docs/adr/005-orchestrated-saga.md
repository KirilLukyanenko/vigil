# ADR-005: Orchestrated saga in Payments

Status: accepted (2026-11-24)

## Decision
The Payments service owns the payment's state machine. It sends commands to the ledger and reacts to events from
the ledger, risk and cases. State, transitions and deadlines are persisted in the `payments` table; a deadline
sweeper moves overdue reviews to release.

## Why not choreography
With choreography the flow exists only as the sum of every service's subscriptions, and nobody can answer "where
is payment X and what happens next" from one place. A payment flow has compensations (release funds) and
deadlines, which an orchestrator handles explicitly.

## Why not a workflow engine (Temporal, MassTransit sagas)
The flow is small and fixed. A hand-written state machine is a few hundred lines with a unit test per transition;
a workflow engine adds a cluster and a programming model. Revisit if flows multiply.
