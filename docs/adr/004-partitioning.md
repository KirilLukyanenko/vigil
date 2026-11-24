# ADR-004: Partition key is the payer account

Status: accepted (2026-11-24)

## Decision
Every message about a payment is keyed by the payer's account id. One account therefore lives on one partition,
and each consumer group processes that account's messages in order: a single writer per account. Velocity
features in risk are per payer, so they are partition-local too. Ledger version checks remain as a second guard.

## Consequences
- A very hot payer would limit throughput to one partition. Payees (merchants) are hot, payers are not, which is
  why the payer is the key. Credits to a merchant account rely on row locks in the ledger.
- Changing the partition count remaps keys. Topics are created with 12 partitions and never resized; a resize
  would be a new topic version.
