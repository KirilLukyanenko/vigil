# Runbook: the lab environment

The lab is one GCP spot VM running k3s ([ADR-009](../adr/009-platform.md)). It exists to run the platform, the
load and chaos tests and demos, and costs almost nothing while stopped. Everything is driven by scripts in
`deploy/lab/` (Windows PowerShell 5.1 or PowerShell 7); every script is safe to run again.

| Step | Command | Time |
|---|---|---|
| Bring the VM up (create or start), open the API tunnel | `.\deploy\lab\up.ps1` | 3-4 min first time, ~2 min after |
| Install the platform | `.\deploy\lab\install-platform.ps1` | ~10 min first time |
| Deploy the services | `.\deploy\lab\deploy-apps.ps1` | ~3 min |
| Status, auto-stop time and cost | `.\deploy\lab\status.ps1` | |
| Stop (disk kept) | `.\deploy\lab\down.ps1` | ~1 min |
| Delete everything | `.\deploy\lab\destroy.ps1 -Confirm` | ~1 min |

Prerequisites on the laptop: `gcloud` (logged in, with the project id in `VIGIL_GCP_PROJECT` or `deploy/lab/.project`), `kubectl`, Docker Desktop
(Helm runs in a container for the app deploys; k6 runs in one locally). No Helm, k6 or Terraform install needed.

## What the lab is

- **VM** `vigil-lab`, `europe-central2-a`, e2-standard-8 (8 vCPU, 32 GB), spot, Ubuntu 24.04, 60 GB pd-balanced,
  label `app=vigil`, network tag `vigil-lab`, shielded VM, **no service account** (pods find no GCP token in the
  metadata server; nothing on the VM needs Google APIs).
- **k3s** v1.36.6+k3s1 without Traefik and ServiceLB, Secrets encrypted at rest. Kubernetes 1.36 is inside the
  support window of every operator used (CloudNativePG 1.30 and KEDA 2.21 support 1.34-1.36).
- **The Kubernetes API is never published.** No firewall rule opens 6443, and the VM drops 6443 and the kubelet
  port (10250) on its VPC interface, because the default VPC lets every VM in the project talk to every other.
  kubectl reaches the API through `gcloud compute ssh -- -L 16443:localhost:6443` (plain SSH; `-UseIap` sends it
  through Identity-Aware Proxy instead).
- **Platform** (`deploy/platform/`, installed by k3s's helm-controller from `HelmChart` resources, so no Helm on
  the laptop):

  | Namespace | What | Version (checked 2026-11-24) |
  |---|---|---|
  | `kafka` | Strimzi operator; Kafka `vigil`: 3 KRaft nodes (controller+broker), `min.insync.replicas=2`; 6 topics x 12 partitions x RF 3 and 8 DLQs; Kafka Exporter | Strimzi 1.3.1, Kafka 4.3.2 |
  | `cnpg-system`, `data` | CloudNativePG; cluster `vigil-pg` with `paymentsdb`, `ledgerdb`, `casesdb`, one owner role each | operator 1.30.2, PostgreSQL 18.7 |
  | `data` | Redis for risk (single instance, AOF) | Redis 8.10.3 |
  | `keda` | KEDA (consumer-lag autoscaling) | 2.21.1 |
  | `observability` | OpenTelemetry Collector -> Prometheus (OTLP receiver), Tempo, Loki; Grafana | collector 0.165.0, kube-prometheus-stack 93.9.0, Tempo 3.1.1, Loki 3.7.10, Grafana 13.3.1 |
  | `argocd` (optional) | Argo CD + ApplicationSet for the services | Argo CD 3.6.2 |
  | `vigil` | The services (`deploy/charts/vigil-service`) | |

## Bring it up

```powershell
.\deploy\lab\up.ps1                 # -Hours 8 for a long session; -UseIap to SSH through IAP
$env:KUBECONFIG = "$PWD\deploy\lab\.kubeconfig"
kubectl get nodes
```

`up.ps1` creates the VM if it does not exist (startup script `deploy/lab/startup.sh` installs k3s on first boot),
starts it if it is stopped, waits for k3s, writes `deploy/lab/.kubeconfig` (cluster-admin, readable only by you,
gitignored) and opens the tunnel as a hidden background process. The tunnel dies when the laptop sleeps or the
network changes: run `up.ps1` again, it only reopens what is missing.

Spot capacity can be short. If create or start fails with a resource-exhausted error, retry later or use another
zone (`-Zone europe-central2-b`; then pass the same `-Zone` to every script).

## Install the platform

```powershell
.\deploy\lab\install-platform.ps1                       # -PostgresInstances 3 for HA, -ArgoCD for GitOps
```

It applies namespaces, generates credentials into Secrets on first run (Postgres roles, Redis, Grafana admin;
never printed, never rotated by a re-run), installs the operators and the observability charts, then the Kafka
cluster, topics, Postgres cluster, Redis and alert rules, and waits until all are ready.

If a chart does not come up: `kubectl get helmcharts,jobs -n kube-system`, then
`kubectl logs -n kube-system job/helm-install-<chart>`.

Upgrading a platform component: change `version:` (and values) in its `deploy/platform/**` file and run the
script again; the helm-controller upgrades the release. Helm never upgrades CRDs, so for Strimzi, CloudNativePG,
KEDA and kube-prometheus-stack apply the new release's CRDs first, as each project's upgrade notes describe.

### Argo CD (optional)

The repository is private, so Argo CD needs a credential. Use a read-only **deploy key** (scoped to this one
repository, unlike a personal token): `ssh-keygen -t ed25519 -f vigil-argocd` (empty passphrase: Argo CD cannot type one), add `vigil-argocd.pub`
under GitHub > KirilLukyanenko/vigil > Settings > Deploy keys (no write access), then either store the private key
in GCP Secret Manager as `vigil-argocd-deploy-key` or pass `-ArgoRepoKeyPath .\vigil-argocd`. With Argo CD on,
releases come from `deploy/charts/values/<service>.yaml` on `main` (CI commits `image.digest`), and
`deploy-apps.ps1` only refreshes Secrets (`-SecretsOnly`).

## Deploy the services

```powershell
docker login ghcr.io                                    # once, to resolve image digests of private packages
.\deploy\lab\deploy-apps.ps1                            # images tagged with the current commit SHA
.\deploy\lab\deploy-apps.ps1 -Tag <sha> -Services payments
```

Per service it runs `helm upgrade --install` (Helm in a container) with the image **pinned by digest**, after
creating the service's Secrets in `vigil`: database credentials copied from `data`, the Redis password, the
Anthropic key for the agent (Secret Manager `vigil-anthropic-api-key` or `$env:ANTHROPIC_API_KEY`; without it the
agent runs with the investigator off) and a GHCR pull secret (Secret Manager `vigil-ghcr-read-token` or
`$env:GHCR_TOKEN`, a token with `read:packages` only). Secret values are passed on stdin and never printed.

Check: `kubectl get pods -n vigil`, then `kubectl port-forward -n vigil svc/payments 8080:8080` and
`GET http://localhost:8080/accounts/demo`.

## Open Grafana

```powershell
kubectl port-forward -n observability svc/grafana 3000:80
[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String((kubectl get secret grafana-admin -n observability -o jsonpath="{.data.admin-password}")))
```

http://localhost:3000, user `admin`. Data sources: Prometheus (with exemplar links to traces), Tempo (traces,
service map from the collector's service-graph metrics, links to logs), Loki (logs with trace links). Vigil's
alert rules (`deploy/platform/observability/alerts.yaml`: unbalanced ledger, stale reconciliation, new dead letters, consumer lag,
under-replicated partitions, the POST /payments latency SLO, payments without a decision, server errors, volume drops,
pods not ready or restarting) are under Alerting > Alert rules; the lab has no
Alertmanager, so nothing pages.

To show Grafana or the API to someone without the tunnel, `.\deploy\lab\expose.ps1` opens NodePorts to **one IP**
(yours by default) with a GCP firewall rule; `.\deploy\lab\expose.ps1 -Revoke` closes them. Plain HTTP: revoke
after the demo.

## Run the load test

In the cluster, so the SSH tunnel is not what gets measured (details and options in
[loadtest/README.md](../../loadtest/README.md)):

```powershell
kubectl create configmap k6-payments -n vigil --from-file=payments.js=loadtest/payments.js --dry-run=client -o yaml | kubectl apply -f -
kubectl delete job k6-payments -n vigil --ignore-not-found
kubectl apply -f loadtest/k6-job.yaml
kubectl logs -n vigil job/k6-payments -f
```

The thresholds are the SLOs (POST /payments p99 < 150 ms at 300/s, time to decision p99 < 2 s, identical
responses on idempotent replays). Afterwards check the money invariant: the ledger's reconciliation must be
healthy (`kubectl port-forward -n vigil svc/ledger 8081:8080`, `GET http://localhost:8081/reconciliation`) and
`vigil_ledger_unbalanced_entries` must be 0.

## Shut down

```powershell
.\deploy\lab\down.ps1                  # stop: compute billing ends, disk and cluster state are kept
.\deploy\lab\destroy.ps1 -Confirm      # delete the VM and its disk; up.ps1 rebuilds from the repository
```

### The auto-stop safety net

A forgotten lab must not run for days. `startup.sh` installs a systemd timer (`vigil-autostop.timer`, every 5
minutes) that powers the VM off when **both** hold:

- uptime is at least `/etc/vigil/autostop-hours` (from VM metadata `vigil-autostop-hours`, default 4), and
- the current time is past `/etc/vigil/keep-alive-until`.

Every `up.ps1` run writes `keep-alive-until = now + -Hours` (default 4), so the lab stays up at least that long
after you last touched it. A guest power-off leaves the instance stopped (disk kept), exactly like `down.ps1`.
To extend a session, run `up.ps1 -Hours N` again; to change the base limit,
`gcloud compute instances add-metadata vigil-lab --zone europe-central2-a --metadata vigil-autostop-hours=N`
and reboot. To see it work: `sudo journalctl -t vigil-autostop` on the VM. `status.ps1` shows the expected
stop time. Spot preemption also stops the VM (termination action STOP); `up.ps1` starts it again.

## Cost

List prices, europe-central2, from the Cloud Billing Catalog API on 2026-11-24 (service Compute Engine,
SKUs "Spot Preemptible E2 Instance Core/Ram running in Warsaw", "Balanced PD Capacity in Warsaw",
"External IP Charge on a Spot Preemptible VM"):

| Item | Price | e2-standard-8 lab |
|---|---|---|
| Spot E2 vCPU | $0.013380 / vCPU-hour | 8 vCPU = $0.107/h |
| Spot E2 memory | $0.001796 / GB-hour | 32 GB = $0.057/h |
| External IPv4 on a spot VM | $0.0025 / hour, while running | $0.0025/h |
| pd-balanced | $0.13 / GB-month, always | 60 GB = $7.80/month |
| **Running** | | **~$0.167/h** (on-demand would be ~$0.33/h) |

A typical month of 4-hour sessions on 20 days: 80 h x $0.167 + $7.80 = **about $21**. Stopped all month: $7.80.
Destroyed: $0. Spot prices change; `status.ps1` takes the rates as parameters. Egress (image pulls are ingress
and free; the Anthropic API calls are small) is negligible.

## Troubleshooting

- **`up.ps1` waits for k3s forever** — boot log: `gcloud compute ssh vigil-lab --zone europe-central2-a --command "sudo journalctl -u google-startup-scripts -n 80"`.
- **kubectl: connection refused on 127.0.0.1:16443** — the tunnel is gone (sleep, network change): `up.ps1`.
- **Pods Pending with Insufficient memory** — the lab is sized for the stack above plus a few replicas per
  service; check `kubectl top nodes` and the KEDA max replicas in `deploy/charts/values`.
- **A service crash-loops on start** — `kubectl logs -n vigil deploy/<service>`; Postgres credentials and Kafka
  topics are created by `install-platform.ps1`, the per-namespace copies by `deploy-apps.ps1`.
