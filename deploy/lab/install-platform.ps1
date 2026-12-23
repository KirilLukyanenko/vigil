<#
.SYNOPSIS
  Installs the Vigil platform on the lab cluster: Strimzi + Kafka, CloudNativePG + Postgres, Redis, KEDA, the
  observability stack (OpenTelemetry Collector, Prometheus, Tempo, Loki, Grafana) and optionally Argo CD.
  Safe to run again: everything is declarative and existing credentials are kept.

.DESCRIPTION
  Operators and charts are k3s HelmChart resources (helm.cattle.io/v1, deploy/platform/**): the in-cluster
  helm-controller installs and upgrades them, so no Helm is needed on this machine. Custom resources (Kafka,
  topics, Postgres cluster, alerts) are applied with kubectl once their CRDs exist.

  Credentials (Postgres roles, Redis, Grafana admin) are generated here on first install, straight into
  Kubernetes Secrets; they are never printed or written to disk. Read one when needed, e.g. Grafana:
    kubectl get secret grafana-admin -n observability -o jsonpath='{.data.admin-password}'  (base64)

.EXAMPLE
  .\deploy\lab\install-platform.ps1
  .\deploy\lab\install-platform.ps1 -PostgresInstances 3          # HA Postgres for the failover chaos test
  .\deploy\lab\install-platform.ps1 -ArgoCD                       # plus GitOps (needs a deploy key, see below)
#>
param(
    # 1 = single instance (lab default); 3 = primary + 2 streaming replicas with automated failover.
    [ValidateSet(1, 3)] [int] $PostgresInstances = 1,
    # Install Argo CD and the ApplicationSet for the services. The repository is private, so Argo CD needs a
    # read-only deploy key: -ArgoRepoKeyPath <private key file>, or GCP Secret Manager secret
    # vigil-argocd-deploy-key (read with your gcloud credentials; nothing is created in GCP).
    [switch] $ArgoCD,
    [string] $ArgoRepoKeyPath,
    [string] $Project = $env:VIGIL_GCP_PROJECT,
    [string] $Kubeconfig = (Join-Path $PSScriptRoot ".kubeconfig"),
    [int] $TimeoutMinutes = 20
)

. (Join-Path $PSScriptRoot "common.ps1")
Assert-ClusterReachable
$timeout = "$($TimeoutMinutes)m"

# kubectl apply with a few retries: right after an operator starts, its admission webhook can refuse calls
# for a few seconds.
function Invoke-Apply([string] $What, [string] $Yaml) {
    for ($i = 1; ; $i++) {
        Invoke-Kubectl -What $What -Arguments @("apply", "-f", "-") -InputText $Yaml -AllowFail -Capture | Out-Null
        if ($script:LastNativeExitCode -eq 0) { return }
        if ($i -ge 4) { Invoke-Kubectl -What $What -Arguments @("apply", "-f", "-") -InputText $Yaml; return }
        Start-Sleep -Seconds 15
    }
}

function Apply-File([string] $Relative) {
    Write-Host "  apply $Relative"
    Invoke-Apply -What "apply $Relative" -Yaml ([IO.File]::ReadAllText((Join-Path $PlatformDir $Relative)))
}

function Test-Exists([string[]] $What) {
    Invoke-Kubectl -Arguments (@("get") + $What + "--ignore-not-found" + "-o" + "name") -Capture -AllowFail | Out-String |
        ForEach-Object { $_.Trim().Length -gt 0 }
}

# Creates a Secret only if it does not exist: re-running never rotates credentials behind the operators' backs.
# Values travel on stdin, not on the command line.
function New-SecretIfMissing([string] $Namespace, [string] $Name, [string] $Type, [hashtable] $Data, [hashtable] $Labels = @{}) {
    if (Test-Exists @("secret", $Name, "-n", $Namespace)) { Write-Host "  secret $Namespace/$Name exists, kept"; return }
    $labelYaml = ($Labels.GetEnumerator() | ForEach-Object { "    $($_.Key): `"$($_.Value)`"" }) -join "`n"
    $dataYaml = ($Data.GetEnumerator() | ForEach-Object { "  $($_.Key): `"$($_.Value)`"" }) -join "`n"
    $yaml = "apiVersion: v1`nkind: Secret`nmetadata:`n  name: $Name`n  namespace: $Namespace`n  labels:`n    app.kubernetes.io/part-of: vigil-platform`n$labelYaml`ntype: $Type`nstringData:`n$dataYaml`n"
    Invoke-Kubectl -What "create secret $Namespace/$Name" -Arguments @("apply", "-f", "-") -InputText $yaml | Out-Null
    Write-Host "  secret $Namespace/$Name created"
}

# Waits until a CRD is registered (the helm-controller job installs it) and established.
function Wait-Crd([string] $Name) {
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while (-not (Test-Exists @("crd", $Name))) {
        if ((Get-Date) -gt $deadline) { throw "CRD $Name did not appear. Check: kubectl get helmcharts,jobs -n kube-system, then kubectl logs -n kube-system job/helm-install-<chart>" }
        Start-Sleep -Seconds 5
    }
    Invoke-Kubectl -What "wait for CRD $Name" -Arguments @("wait", "--for=condition=Established", "crd/$Name", "--timeout=2m") | Out-Null
}

function Wait-Rollout([string] $Namespace, [string] $Workload) {
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while (-not (Test-Exists @($Workload, "-n", $Namespace))) {
        if ((Get-Date) -gt $deadline) { throw "$Namespace/$Workload did not appear." }
        Start-Sleep -Seconds 5
    }
    Write-Host "  waiting for $Namespace/$Workload"
    Invoke-Kubectl -What "rollout of $Namespace/$Workload" -Arguments @("rollout", "status", $Workload, "-n", $Namespace, "--timeout=$timeout") | Out-Null
}

# --- 1. Namespaces and credentials -----------------------------------------------------------------------------------
Write-Host "Namespaces and credentials..."
Apply-File "namespaces.yaml"
foreach ($svc in @("payments", "ledger", "cases")) {
    # CloudNativePG reads username/password; cnpg.io/reload makes it apply a changed password.
    New-SecretIfMissing -Namespace "data" -Name "vigil-db-$svc" -Type "kubernetes.io/basic-auth" `
        -Data @{ username = $svc; password = (New-RandomSecret) } -Labels @{ "cnpg.io/reload" = "true" }
}
New-SecretIfMissing -Namespace "data" -Name "vigil-redis" -Type "Opaque" -Data @{ password = (New-RandomSecret) }
New-SecretIfMissing -Namespace "observability" -Name "grafana-admin" -Type "Opaque" `
    -Data @{ "admin-user" = "admin"; "admin-password" = (New-RandomSecret 24) }

# --- 2. Operators and observability charts (in-cluster Helm) ---------------------------------------------------------
Write-Host "Operators and charts (k3s helm-controller)..."
foreach ($f in @("operators/strimzi.yaml", "operators/cloudnative-pg.yaml", "operators/keda.yaml",
        "observability/kube-prometheus-stack.yaml", "observability/tempo.yaml", "observability/loki.yaml",
        "observability/otel-collector.yaml")) {
    Apply-File $f
}

Write-Host "Waiting for CRDs and operators..."
foreach ($crd in @("kafkas.kafka.strimzi.io", "kafkanodepools.kafka.strimzi.io", "kafkatopics.kafka.strimzi.io",
        "clusters.postgresql.cnpg.io", "databases.postgresql.cnpg.io", "scaledobjects.keda.sh",
        "podmonitors.monitoring.coreos.com", "prometheusrules.monitoring.coreos.com")) {
    Wait-Crd $crd
}
Wait-Rollout "kafka" "deployment/strimzi-cluster-operator"
# The CloudNativePG webhook must answer before a Cluster can be created.
Wait-Rollout "cnpg-system" "deployment/cloudnative-pg"
Wait-Rollout "keda" "deployment/keda-operator"

# --- 3. Kafka, Postgres, Redis, alerts -------------------------------------------------------------------------------
Write-Host "Kafka, Postgres, Redis and alerts..."
Apply-File "kafka/cluster.yaml"
Apply-File "kafka/topics.yaml"
Apply-File "kafka/monitoring.yaml"
$pg = [IO.File]::ReadAllText((Join-Path $PlatformDir "postgres/cluster.yaml"))
$pg = [regex]::Replace($pg, "(?m)^  instances: \d+", "  instances: $PostgresInstances")
Write-Host "  apply postgres/cluster.yaml (instances: $PostgresInstances)"
Invoke-Apply -What "apply postgres/cluster.yaml" -Yaml $pg
Apply-File "redis/redis.yaml"
Apply-File "observability/alerts.yaml"

Write-Host "Waiting for Kafka (3 brokers), topics, Postgres and Redis..."
Invoke-Kubectl -What "Kafka ready" -Arguments @("wait", "kafka/vigil", "-n", "kafka", "--for=condition=Ready", "--timeout=$timeout") | Out-Null
Invoke-Kubectl -What "topics ready" -Arguments @("wait", "kafkatopic", "--all", "-n", "kafka", "--for=condition=Ready", "--timeout=5m") | Out-Null
Invoke-Kubectl -What "Postgres ready" -Arguments @("wait", "cluster/vigil-pg", "-n", "data", "--for=condition=Ready", "--timeout=$timeout") | Out-Null
Wait-Rollout "data" "statefulset/redis"

Write-Host "Waiting for the observability stack..."
Wait-Rollout "observability" "deployment/grafana"
Wait-Rollout "observability" "deployment/otel-collector"
Wait-Rollout "observability" "statefulset/tempo"
Wait-Rollout "observability" "statefulset/loki"
Wait-Rollout "observability" "statefulset/prometheus-kps-prometheus"

# --- 4. Argo CD (optional) -------------------------------------------------------------------------------------------
if ($ArgoCD) {
    Write-Host "Argo CD..."
    if ($ArgoRepoKeyPath) {
        $key = [IO.File]::ReadAllText((Resolve-Path $ArgoRepoKeyPath))
    } else {
        $key = (Invoke-GCloud -What "read deploy key from Secret Manager (vigil-argocd-deploy-key)" -Capture -Arguments @(
                "secrets", "versions", "access", "latest", "--secret=vigil-argocd-deploy-key")) -join "`n"
    }
    if ($key -notmatch "PRIVATE KEY") { throw "The Argo CD deploy key does not look like an SSH private key." }
    Apply-File "argocd/argo-cd.yaml"
    Wait-Crd "applicationsets.argoproj.io"
    Wait-Rollout "argocd" "deployment/argocd-repo-server"
    # Repository credential: a read-only deploy key on KirilLukyanenko/vigil (GitHub > Settings > Deploy keys).
    $indented = (($key.Trim() -split "`r?`n") | ForEach-Object { "    $_" }) -join "`n"
    $repo = "apiVersion: v1`nkind: Secret`nmetadata:`n  name: repo-vigil`n  namespace: argocd`n  labels:`n    argocd.argoproj.io/secret-type: repository`ntype: Opaque`nstringData:`n  type: git`n  url: git@github.com:KirilLukyanenko/vigil.git`n  sshPrivateKey: |`n$indented`n"
    Invoke-Kubectl -What "Argo CD repository secret" -Arguments @("apply", "-f", "-") -InputText $repo | Out-Null
    Apply-File "argocd/applicationset.yaml"
}

Write-Host ""
Write-Host "Platform is ready." -ForegroundColor Green
Write-Host "Grafana:  kubectl --kubeconfig '$Kubeconfig' port-forward -n observability svc/grafana 3000:80   -> http://localhost:3000 (user admin)"
Write-Host 'Password: [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String((kubectl get secret grafana-admin -n observability -o jsonpath="{.data.admin-password}")))'
if ($ArgoCD) {
    Write-Host "Argo CD:  kubectl --kubeconfig '$Kubeconfig' port-forward -n argocd svc/argocd-server 8080:80    -> http://localhost:8080 (user admin)"
    Write-Host 'Password: [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String((kubectl get secret argocd-initial-admin-secret -n argocd -o jsonpath="{.data.password}")))'
}
Write-Host "Next: .\deploy\lab\deploy-apps.ps1"
