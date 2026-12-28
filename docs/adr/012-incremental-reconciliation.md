# ADR-012: The periodic reconciliation reads only what is new

Status: accepted (2026-12-28)

## Context
Every ledger replica recomputed all invariants from the whole journal every 30 seconds. With 2.4 million postings one
run took about 3 seconds on the lab, and about 29 on a node short of CPU, where it hit the 30-second command timeout:
the check failed exactly when the system was in trouble. The cost grew with history and was paid by up to four
replicas for the same answer.

## Decision
- **One replica checks for all.** Every 10 seconds each replica tries a Postgres advisory lock and, holding it, looks
  whether the last check is 30 seconds old. The lock alone is not enough: replicas tick at different moments and
  would each run a check of their own.
- **The result is a row, `reconciliation_state`, and every replica exports its gauges from it.** If only the replica
  that ran the check exported, a finding would stay in the others' gauges, or in those of a former runner, after it
  was fixed. Now `max(...) > 0` fires and clears within one tick (10 seconds) of the check that saw the change.
- **A check starts where the previous one ended.** `reconciliation_balances` holds each account's sum of postings up
  to the previous check; the new postings are added to it. The other counts change by what the new rows changed.
- **Balances are compared for every account, every time**, with the sum from the journal and never with an earlier
  balance. A balance changed by hand is found by the next check although nothing was posted, and stays reported until
  it is corrected. This part grows with the number of accounts, not with history.
- **"New" is decided by transaction, not by id.** Ids are handed out before commit, so a slow transaction can commit
  a posting below the highest id already seen. Rows carry `tx_id`; new are those not visible in the previous check's
  `pg_snapshot`. Without this a slow payment would raise a false `LedgerBalanceMismatch`.
- **A full check still runs**: the first time, every hour, and at once when Postgres' own counters show an update or a
  delete in the append-only journal (somebody went past its triggers), which an incremental check cannot see. It
  also rebuilds the checkpoint. If it fails, the incremental checks go on and it is tried again after 10 minutes.
- `ReconciliationReport.RunAsync` and `GET /reconciliation` still read everything and depend on no checkpoint. They
  stay the oracle for load and chaos tests (ADR-011). Their timeout is now 2 minutes.
- `vigil_ledger_reconciliation_age_seconds` and the alert `LedgerReconciliationStale` cover the new way to fail: no
  replica checks, and the other gauges keep their last, healthy values.

## Measured
`ReconciliationBenchmark` in the ledger tests (2026-12-28): Postgres 18.6 in a container on a laptop, 4 CPUs, the
lab's memory settings, 5 000 customers. CPU is that of the Postgres container.

| | 604 000 postings | 2 386 000 postings | 2 386 000 postings, 0.4 CPU |
|---|---|---|---|
| Before: everything, every replica | 1.1 s, 1.8 CPU-s | 2.3-2.6 s, 3.7-4.0 CPU-s | 11.5 s, 4.6 CPU-s |
| Now: 30 s of 100 payments/s (12 000 postings) | 57-62 ms, 0.08-0.09 CPU-s | 60-64 ms, 0.08-0.10 CPU-s | 115 ms, 0.08 CPU-s |
| Now: nothing new | 8-18 ms | 8-10 ms | |
| Now: the hourly full check | 1.2 s, 1.9 CPU-s | 2.7 s, 4.0 CPU-s | |

With four replicas and 2.4 million postings that is about 0.5 of a core all the time before, and about 0.004 now,
the hourly full check included. It has not been measured on the lab under load yet.

What it costs: 8 bytes and one index entry per journal row, about 2 microseconds per inserted row in a bulk insert.
The migration took 0.4 s on 2.4 million postings; it blocks writes to the ledger for that time.

## Alternatives rejected
- **Only a lock, still reading everything**: four times cheaper, but the cost still grows with history and the check
  still times out on a busy node.
- **Checkpoint by posting id, or by id with a safety delay**: loses rows of transactions slower than the delay.
- **Checkpoint only the accounts that had postings**: misses a balance edited in `accounts`, a real recorded incident.

## Consequences
- An edit of old journal rows that the counters do not show (`TRUNCATE`, or an insert with a forged `tx_id`) is found
  by the hourly check, not within 30 seconds.
- After a logical restore into another cluster (`pg_dump`), the old transaction ids mean nothing and the incremental
  check raises false alarms. Before starting the ledger, set `tx_id` in both journal tables (append-only triggers
  disabled) and `reconciliation_state.snapshot` to NULL; the first check is then a full one.
  Failover and physical restore are not affected.
