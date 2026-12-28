# ADR-002: Double-entry ledger and money representation

Status: accepted (2026-11-24)

## Decision
- Amounts are `long` minor units plus an ISO 4217 currency code. Never floating point.
- The ledger is append-only: `journal_entries` and `postings`. A posting debits or credits one account; the
  postings of one entry sum to zero per currency. A cached balance with a version column on `accounts` makes reads
  cheap and is updated in the same transaction as the postings.
- Holds are postings too: reserve moves funds from the payer's account to the holds account; capture moves them
  from holds to the payee; release moves them back. Nothing in the journal is ever updated or deleted.
- The invariant is enforced three times: in the domain code, by a deferred constraint trigger in Postgres, and by
  a reconciliation check that recomputes it and exports `vigil_ledger_unbalanced_entries` (must be 0). How often it
  reads what: ADR-012.
- Each journal entry carries the payment id and the operation (reserve, capture, release) under a unique
  constraint, so a duplicate command can never post twice, even if the inbox were bypassed.

## Consequences
Corrections are new entries (reversals), never edits, which is what auditors expect.
