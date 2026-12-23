<#
.SYNOPSIS
  Deploys the Vigil services to the lab: creates their Secrets, resolves image digests and runs
  `helm upgrade --install` per service (Helm in a container, so nothing to install locally).

.DESCRIPTION
  Per service: deploy/charts/vigil-service + deploy/charts/values/<service>.yaml, image pinned by digest
  (docs/architecture.md section 7). Releases go in dependency order: ledger (seeds the demo accounts), risk,
  payments, then cases, agent, simulator.

  Secrets in the vigil namespace:
    vigil-db-<service>  copied from the data namespace (generated there by install-platform.ps1)
    vigil-redis         copied from the data namespace
    vigil-anthropic     agent only: GCP Secret Manager "vigil-anthropic-api-key", or $env:ANTHROPIC_API_KEY
    ghcr-pull           GHCR read token: Secret Manager "vigil-ghcr-read-token", or $env:GHCR_TOKEN
                        (a token with read:packages only). Skipped if neither exists (public images).
  Secret values are passed to kubectl on stdin and never printed.

  If Argo CD manages the services (install-platform.ps1 -ArgoCD), it owns the releases: this script then only
  refreshes Secrets (-SecretsOnly).

.EXAMPLE
  .\deploy\lab\deploy-apps.ps1                                   # images tagged with the current commit
  .\deploy\lab\deploy-apps.ps1 -Tag 3f2c1ab -Services payments
  .\deploy\lab\deploy-apps.ps1 -SecretsOnly
  .\deploy\lab\deploy-apps.ps1 -DryRun -NoDigestPinning -Tag test    # validate against the cluster, change nothing
#>
param(
    [ValidateSet("ledger", "risk", "payments", "cases", "agent", "simulator")]
    [string[]] $Services = @("ledger", "risk", "payments", "cases", "agent"),
    # Image tag CI pushed; default: the full SHA of the checked-out commit.
    [string] $Tag,
    # Deploy by tag instead of resolving the digest (only for images that are not in a registry yet).
    [switch] $NoDigestPinning,
    [switch] $SecretsOnly,
    # Render and validate against the live API server (helm --dry-run=server) without changing anything.
    [switch] $DryRun,
    [string] $Project = $env:VIGIL_GCP_PROJECT,
    [string] $Kubeconfig = (Join-Path $PSScriptRoot ".kubeconfig"),
    [string] $Registry = "ghcr.io/kirillukyanenko",
    [string] $GhcrUser = "KirilLukyanenko",
    [string] $HelmImage = "alpine/helm:3.22.1",
    [string] $Namespace = "vigil"
)

. (Join-Path $PSScriptRoot "common.ps1")
Assert-ClusterReachable
$docker = Resolve-Program "docker"

$order = @("ledger", "risk", "payments", "cases", "agent", "simulator")
$Services = @($order | Where-Object { $Services -contains $_ })

$argo = Invoke-Kubectl -Arguments @("get", "applicationset", "vigil", "-n", "argocd", "--ignore-not-found", "-o", "name") -Capture -AllowFail
if (($argo -join "").Trim() -and -not $SecretsOnly) {
    throw "Argo CD manages the services (applicationset/vigil). Deploy by committing image digests to deploy/charts/values, or run with -SecretsOnly."
}

function Get-SecretField([string] $Ns, [string] $Name, [string] $Field) {
    $v = Invoke-Kubectl -What "read secret $Ns/$Name" -Capture -Arguments @("get", "secret", $Name, "-n", $Ns, "-o", "jsonpath={.data.$Field}")
    return ($v -join "").Trim()
}

function Set-Secret([string] $Name, [string] $Type, [hashtable] $Base64Data) {
    $lines = ($Base64Data.GetEnumerator() | ForEach-Object { "  $($_.Key): $($_.Value)" }) -join "`n"
    $yaml = "apiVersion: v1`nkind: Secret`nmetadata:`n  name: $Name`n  namespace: $Namespace`n  labels:`n    app.kubernetes.io/part-of: vigil`ntype: $Type`ndata:`n$lines`n"
    $apply = @("apply", "-f", "-")
    if ($DryRun) { $apply += "--dry-run=server" }
    Invoke-Kubectl -What "write secret $Namespace/$Name" -Arguments $apply -InputText $yaml | Out-Null
    Write-Host "  secret $Namespace/$Name"
}

function ConvertTo-Base64([string] $Text) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Text)) }

# Secret Manager first, environment variable second; $null if neither.
function Get-ExternalSecret([string] $SecretManagerName, [string] $EnvName) {
    $v = Invoke-GCloud -What "read $SecretManagerName" -Capture -AllowFail -Arguments @("secrets", "versions", "access", "latest", "--secret=$SecretManagerName")
    if ($script:LastNativeExitCode -eq 0 -and ($v -join "").Trim()) { return ($v -join "`n").Trim() }
    $e = [Environment]::GetEnvironmentVariable($EnvName)
    if ($e) { return $e.Trim() }
    return $null
}

# --- 1. Secrets ------------------------------------------------------------------------------------------------------
Write-Host "Secrets in namespace $Namespace..."
$dbOwners = @{ payments = "vigil-db-payments"; ledger = "vigil-db-ledger"; cases = "vigil-db-cases" }
foreach ($svc in $Services) {
    if ($dbOwners.ContainsKey($svc)) {
        $n = $dbOwners[$svc]
        Set-Secret -Name $n -Type "kubernetes.io/basic-auth" -Base64Data @{
            username = (Get-SecretField "data" $n "username"); password = (Get-SecretField "data" $n "password") }
    }
}
if ($Services -contains "risk") {
    Set-Secret -Name "vigil-redis" -Type "Opaque" -Base64Data @{ password = (Get-SecretField "data" "vigil-redis" "password") }
}
if ($Services -contains "agent") {
    $key = Get-ExternalSecret "vigil-anthropic-api-key" "ANTHROPIC_API_KEY"
    if ($key) {
        Set-Secret -Name "vigil-anthropic" -Type "Opaque" -Base64Data @{ "api-key" = (ConvertTo-Base64 $key) }
    } else {
        Write-Host "  No Anthropic key (Secret Manager vigil-anthropic-api-key or `$env:ANTHROPIC_API_KEY): the agent runs with the investigator off; cases go to analysts." -ForegroundColor Yellow
    }
}
$pullSecretArgs = @()
$ghcr = Get-ExternalSecret "vigil-ghcr-read-token" "GHCR_TOKEN"
if ($ghcr) {
    $auth = ConvertTo-Base64 "${GhcrUser}:$ghcr"
    $cfg = '{"auths":{"ghcr.io":{"username":"' + $GhcrUser + '","password":"' + $ghcr + '","auth":"' + $auth + '"}}}'
    Set-Secret -Name "ghcr-pull" -Type "kubernetes.io/dockerconfigjson" -Base64Data @{ ".dockerconfigjson" = (ConvertTo-Base64 $cfg) }
    $pullSecretArgs = @("--set", "imagePullSecrets[0].name=ghcr-pull")
} else {
    Write-Host "  No GHCR token (Secret Manager vigil-ghcr-read-token or `$env:GHCR_TOKEN): assuming public images." -ForegroundColor Yellow
}
if ($SecretsOnly) { Write-Host "Secrets refreshed." -ForegroundColor Green; exit 0 }

# --- 2. Images -------------------------------------------------------------------------------------------------------
if (-not $Tag) {
    $Tag = ((Invoke-Native -Exe (Resolve-Program "git") -Arguments @("-C", $RepoRoot, "rev-parse", "HEAD") -What "git rev-parse" -Capture) -join "").Trim()
}
$imageArgs = @{}
foreach ($svc in $Services) {
    $ref = "$Registry/vigil-${svc}:$Tag"
    if ($NoDigestPinning) {
        $imageArgs[$svc] = @("--set", "image.tag=$Tag")
        Write-Host "  $svc -> $ref (tag, not pinned)" -ForegroundColor Yellow
        continue
    }
    # The digest of the multi-arch index: what was pushed under this tag at this moment.
    $digest = (Invoke-Native -Exe $docker -What "resolve digest of $ref (docker login ghcr.io for private images)" -Capture `
            -Arguments @("buildx", "imagetools", "inspect", $ref, "--format", "{{.Manifest.Digest}}")) -join ""
    $digest = $digest.Trim()
    if ($digest -notmatch '^sha256:[0-9a-f]{64}$') { throw "Unexpected digest for ${ref}: '$digest'" }
    $imageArgs[$svc] = @("--set", "image.digest=$digest")
    Write-Host "  $svc -> $ref@$digest"
}

# --- 3. Helm in a container ------------------------------------------------------------------------------------------
# Inside a container 127.0.0.1 is the container itself: point at the host's tunnel through host.docker.internal
# and keep verifying the API server certificate against its "localhost" name.
$dockerKubeconfig = Join-Path $LabDir ".kubeconfig-docker"
$kc = [IO.File]::ReadAllText($Kubeconfig)
$kc = [regex]::Replace($kc, "(?m)^(\s*)server: https://(127\.0\.0\.1|localhost):(\d+)\s*$", '${1}server: https://host.docker.internal:$3' + "`n" + '${1}tls-server-name: localhost')
Write-PrivateFile -Path $dockerKubeconfig -Content $kc

try {
    foreach ($svc in $Services) {
        Write-Host "Deploying $svc..."
        $helmArgs = @("run", "--rm",
            "-v", "${RepoRoot}:/repo:ro",
            "-v", "${dockerKubeconfig}:/kube/config:ro",
            "-e", "KUBECONFIG=/kube/config",
            $HelmImage,
            "upgrade", "--install", $svc, "/repo/deploy/charts/vigil-service",
            "--namespace", $Namespace,
            "-f", "/repo/deploy/charts/values/$svc.yaml") + $imageArgs[$svc] + $pullSecretArgs
        if ($DryRun) {
            $helmArgs += "--dry-run=server"
        } else {
            # Wait for ready pods; on failure the previous release keeps serving (maxUnavailable 0).
            $helmArgs += @("--wait", "--timeout", "6m", "--history-max", "10")
        }
        Invoke-Native -Exe $docker -Arguments $helmArgs -What "helm upgrade $svc (kubectl describe pods -n $Namespace -l app.kubernetes.io/name=$svc)"
    }
} finally {
    Remove-Item $dockerKubeconfig -Force -ErrorAction SilentlyContinue
}

if ($DryRun) { Write-Host "Dry run passed for $($Services -join ', '); nothing was changed." -ForegroundColor Green; exit 0 }
Invoke-Kubectl -Arguments @("get", "pods", "-n", $Namespace, "-o", "wide")
Write-Host "Deployed: $($Services -join ', ') at $Tag." -ForegroundColor Green
Write-Host "Try it:  kubectl port-forward -n $Namespace svc/payments 8080:8080, then GET http://localhost:8080/accounts/demo"
