# Load tests

Measured on the lab (ADR-009): one spot e2-standard-8 VM (8 vCPU, 32 GB) running k3s with everything on it:
three Kafka brokers, Postgres, Redis, the Grafana stack, the services and the k6 job itself. These numbers say what
one shared node does, not what the design can do on a real cluster. Scenario and thresholds:
[loadtest/payments.js](../loadtest/payments.js); SLOs: [architecture §6](architecture.md#6-observability-and-slos).

## 2026-11-24

| Run | Load | Setup | POST /payments p99 | Time to decision p50 / p99 | Errors | Verdict |
|---|---|---|---|---|---|---|
| 1 | 300/s, 7.5 min | 200 demo payers, 1 consumer per pod, KEDA up to 6 pods | 3.54 s | 3.5 s / 6.5 s | 0 of 109 761 | SLOs missed; node CPU at 100 % |
| 2 | 100/s, 4.5 min | 5 000 payers, 1 consumer per pod, KEDA up to 4 | 47 ms | 1.17 s / 5.9 s | 0 of 22 789 | intake OK, decision missed |
| 3 | 100/s, 4.5 min | 4 consumers per pod, KEDA scaling during the run | 103 ms | 0.67 s / 9.7 s, 9 % timeouts | 0 of 22 800 | median better, tail worse |
| 4 | 100/s, 4.5 min | 4 consumers per pod, replicas fixed (4/4/4/2) | **109 ms** | **0.22 s / 1.31 s**, 0 timeouts | 0 of 22 776 | **both SLOs met** |

Across all runs: 169 304 payments, every idempotent replay returned the identical response (0 mismatches), and the
ledger reconciliation stayed healthy: 0 unbalanced entries, 0 cached-balance mismatches, 0 settlements without a
reservation. Open holds (20 158) equal the payments still in review (20 158): each holds exactly one reservation.

## What the runs taught

1. **Synthetic traffic must look like traffic.** Run 1 spread 110 000 payments over 200 payers, about 550 each in
   seven minutes. The velocity rule then sent nearly everything to review, which is correct behaviour and a useless
   test. The demo now has 5 000 payers, seeded in one SQL statement so the ledger still starts quickly.
2. **One consumer per pod serialises the saga.** Each consumer handles its partitions one message at a time, one
   database transaction per message. `Kafka:ConsumersPerInstance` now runs several consumers per process; a
   partition still belongs to one consumer, so per-account order holds. Median time to decision fell from 1.17 s to
   0.22 s.
3. **Autoscaling during a burst costs more than it gives on one node.** Every pod KEDA adds triggers a rebalance of
   each consumer group it joins, and the groups pause. Run 3 (scaling) had a 9.7 s tail; run 4 (fixed replicas, same
   code) had 1.31 s. Next steps: static group membership (`group.instance.id`) so restarts and scale events do not
   revoke every partition, KEDA scale-up stabilisation, and minimum replicas sized for the expected peak.
4. **Capacity budget.** At six replicas each, the requests of the three hot services filled the node, and a rolling
   update could not schedule its surge pod. Lab maximums are now four.
5. **Spot restarts are real.** The VM was pre-empted during the session. After the restart Ubuntu reported a different
   hostname, k3s registered a second node and the Postgres and Kafka volumes, pinned to the first, could not mount.
   The node name is now fixed on first boot; after the fix the cluster came back with all data.

## 2026-12-28: cost of the reconciliation

With 2.4 million postings on the lab, the periodic check took about 3 s in every ledger replica every 30 s, and ran
into its 30 s timeout when the node was short of CPU. It now runs in one replica and reads only new postings: 60 ms
instead of 2.3 s in a local measurement, and flat as history grows. Numbers and design:
[ADR-012](adr/012-incremental-reconciliation.md). The SLO runs above were made with the old check.

## Not yet measured

300/s within the SLOs (needs the tail fixes above, or a second node), chaos runs (Chaos Mesh is not installed yet),
and the AI investigator under load (it ran with no API key, so cases went to analysts).
