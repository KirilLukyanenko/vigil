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
