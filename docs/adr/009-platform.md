# ADR-009: Platform and lab environment

Status: accepted (2026-11-24)

## Decision
- Local: .NET Aspire runs every service with Kafka, Postgres and Redis containers and a dashboard. Aspire is a
  development tool here, not the deployment mechanism.
- Lab: one GCP spot VM with k3s, started by script when needed and stopped afterwards. A stopped VM costs only
  its disk (a few dollars a month) and keeps the cluster, images and data, so the next start takes a couple of
  minutes. `destroy` deletes everything; `up` rebuilds it from this repository.
- Kubernetes stack: a Helm chart per service; Strimzi (Kafka in KRaft mode); CloudNativePG; KEDA scaling consumers
  on lag; Argo CD (GitOps from this repository); OpenTelemetry Collector, Prometheus, Tempo, Loki, Grafana; Chaos
  Mesh for failure tests.
- No service mesh: NetworkPolicies and OpenTelemetry cover what a mesh would give here, without sidecars eating
  the lab VM.

## Why a spot VM with k3s and not a managed cluster
A managed cluster (GKE, AKS) costs money every hour it exists and takes 10+ minutes to create. A spot VM with k3s
starts in a few minutes and costs a fraction; the Helm charts are the same. The charts are cloud-agnostic, so a
managed cluster is a values file away.

## As built (2026-11-24)
- k3s v1.36 (not 1.37): CloudNativePG 1.30 and KEDA 2.21 support up to 1.36.
- Kafka: three combined controller+broker nodes on one VM, plaintext listener restricted by NetworkPolicy only.
  Production would use TLS with one KafkaUser and ACLs per service. Retention sized for the 60 GB disk.
- Secrets: Postgres, Redis and Grafana credentials are generated in the cluster; only the Anthropic key, a GHCR
  read token and an Argo CD deploy key come from outside (Secret Manager or environment). Without a GHCR token,
  images built on the laptop are imported into k3s directly (`deploy-apps.ps1 -NoDigestPinning`).
- No Alertmanager: alerts show in Grafana. Chaos Mesh is not installed yet.
- The node name is fixed on first boot (a spot restart changed the hostname and orphaned the volumes; see
  [load tests](../load-tests.md)).
- Lab maximum replicas fit the node's CPU budget; measured results and next steps are in
  [docs/load-tests.md](../load-tests.md).
