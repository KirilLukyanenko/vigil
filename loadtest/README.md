# Load tests

`payments.js` drives `POST /payments` with an open arrival rate, ramping to `TARGET_RPS` (default 300, the SLO
load) and holding it. Each request carries a fresh `Idempotency-Key`; a fraction (`REPLAY_RATIO`, default 5%)
re-sends an earlier key with the same body and must get the identical response, marked `Idempotent-Replayed`.
A sample of payments (`DECISION_SAMPLE`, default 1%) is polled until it is `Completed` or `Rejected`.

Account ids come from `GET /accounts/demo` in `setup()` (customers pay merchants), so the ledger must be seeding
demo accounts (`Ledger__SeedDemoAccounts=true`, on in Aspire and the lab).

## Thresholds (the SLOs of [docs/architecture.md §6](../docs/architecture.md#6-observability-and-slos))

| Threshold | Why |
|---|---|
| `POST /payments` p99 < 150 ms, errors < 0.1% | Latency SLO at 300 requests/s |
| `time_to_decision` p99 < 2 s, polling timeouts < 1% | Time-to-decision SLO for non-review payments (review-band payments are skipped) |
| `idempotency_mismatches` == 0 | Same key + same body = same response |
| `dropped_iterations` == 0 | The target rate was really offered |

k6 exits non-zero when a threshold fails, so the same command works as a CI gate.

The money invariant is checked after the run, not by k6: the ledger's reconciliation report must be healthy
(`GET /reconciliation` on the ledger, or the `vigil_ledger_unbalanced_entries` metric at 0), as ADR-011 requires.

`time_to_decision` is measured by the client from sending the POST to seeing the final state, with 100 ms polling,
so it slightly overstates the server-side time.

## Against local Aspire

Start the system (`dotnet run --project src/Vigil.AppHost`), take the payments HTTP port from the Aspire dashboard,
then from the repository root (PowerShell):

```powershell
docker run --rm -v "${PWD}\loadtest:/scripts:ro" grafana/k6:2.4.0 run `
  -e BASE_URL=http://host.docker.internal:<payments-port> -e TARGET_RPS=50 -e HOLD=1m /scripts/payments.js
```

`host.docker.internal` is how a container reaches a port on the Windows host. A laptop with every service,
Kafka and Postgres in containers is not where the 300 requests/s SLO is measured; use a lower `TARGET_RPS` for a
functional run.

To keep the end-of-test summary as JSON, add `-v "${PWD}\loadtest\results:/results"` and
`--summary-export /results/summary.json` (`loadtest/results/` is gitignored).

## Against the lab

Measure inside the cluster: through `kubectl port-forward` and the SSH tunnel every request crosses the laptop's
connection and the port-forward stream, which would dominate the latency. `k6-job.yaml` runs the same script as
a Job in the `vigil` namespace and exports k6's metrics to the OpenTelemetry Collector, so Grafana shows load,
latency and consumer lag side by side.

```powershell
$env:KUBECONFIG = "$PWD\deploy\lab\.kubeconfig"
kubectl create configmap k6-payments -n vigil --from-file=payments.js=loadtest/payments.js --dry-run=client -o yaml | kubectl apply -f -
kubectl delete job k6-payments -n vigil --ignore-not-found
kubectl apply -f loadtest/k6-job.yaml
kubectl logs -n vigil job/k6-payments -f      # summary and threshold results at the end
```

Change the rate or duration in the Job's `env` (or `kubectl set env` before it starts). k6 shares the VM with
the system under test; at 300 requests/s it needs about half a core, which the request in the Job reserves.

A quick smoke test through the tunnel is still useful for checking that the API answers:

```powershell
kubectl port-forward -n vigil svc/payments 8080:8080
docker run --rm -v "${PWD}\loadtest:/scripts:ro" grafana/k6:2.4.0 run `
  -e BASE_URL=http://host.docker.internal:8080 -e TARGET_RPS=5 -e RAMP=10s -e HOLD=20s /scripts/payments.js
```

## Options

| Variable | Default | |
|---|---|---|
| `BASE_URL` | `http://localhost:8080` | Payments API |
| `TARGET_RPS` | `300` | Requests per second at the plateau |
| `RAMP` / `HOLD` | `2m` / `5m` | Ramp-up and plateau durations |
| `REPLAY_RATIO` | `0.05` | Share of requests that replay an earlier key and body |
| `DECISION_SAMPLE` | `0.01` | Share of new payments polled to their final state |
| `AUTH_TOKEN` | none | Bearer token, once the API requires JWT |
