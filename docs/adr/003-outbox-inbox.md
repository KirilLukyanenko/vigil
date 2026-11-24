# ADR-003: Transactional outbox and idempotent consumers

Status: accepted (2026-11-24)

## Context
A service must change its database and publish a message atomically. Kafka transactions cover Kafka-to-Kafka
only; they do not include Postgres.

## Decision
- Outbox: messages are inserted into an `outbox` table in the same transaction as the state change. A relay
  publishes them and marks them sent. The relay takes a Postgres advisory lock so one replica publishes at a time,
  and publishes in id order, which keeps per-key order across retries.
- Inbox: every consumer inserts `(consumer, message id)` into an `inbox` table in the handler's transaction. A
  conflict means the message was already handled; the handler is skipped and the offset committed.
- Offsets are committed only after the handler's transaction commits. The result is at-least-once delivery with
  exactly-once effects.

## Alternatives
- Debezium CDC on the outbox table: lower latency and no polling, but a Kafka Connect cluster to run. Planned as an
  option once the polling relay has a measured baseline to compare against.
- Kafka transactions (exactly-once semantics): do not cover the database, so they do not solve this problem.
- Several relays claiming rows with `SKIP LOCKED`: faster, but two relays can then publish one key out of order.
  One active relay per service publishes thousands of messages per second, far above the lab's needs.
