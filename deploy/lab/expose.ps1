<#
.SYNOPSIS
  Opens Grafana and/or the payments API of the lab to ONE IP address (yours, by default) for a demo, or closes
  them again with -Revoke.

.DESCRIPTION
  Day-to-day access needs none of this: `kubectl port-forward` through the SSH tunnel reaches every service.
  Use this only when someone without the tunnel has to see the lab, for example on a call.

  - Creates NodePort Services next to the Helm-managed ones (separate objects, so a Helm upgrade does not undo
    them and -Revoke removes exactly what was added).
  - Creates or updates the GCP firewall rule vigil-lab-expose: TCP to those node ports, from <ip>/32 only, for
    instances tagged vigil-lab. The Kubernetes API (6443) is never part of it.
  - Traffic is plain HTTP. Grafana has its admin password; the payments API relies on its own authentication.
    Revoke when the demo is over; destroy.ps1 removes the rule too.

.EXAMPLE
  .\deploy\lab\expose.ps1                     # Grafana and the API, for this laptop's public IP
  .\deploy\lab\expose.ps1 -Targets grafana
  .\deploy\lab\expose.ps1 -Revoke
#>
param(
    [ValidateSet("grafana", "api")] [string[]] $Targets = @("grafana", "api"),
    [switch] $Revoke,
    # Defaults to this machine's public IPv4 as seen from the internet.
    [string] $SourceIp,
    [int] $GrafanaNodePort = 30300,
    [int] $ApiNodePort = 30080,
    [string] $Project = $env:VIGIL_GCP_PROJECT,
    [string] $Zone = "europe-central2-a",
    [string] $Instance = "vigil-lab",
    [string] $Network = "default",
    [string] $FirewallRule = "vigil-lab-expose",
    [string] $Kubeconfig = (Join-Path $PSScriptRoot ".kubeconfig"),
    [int] $LocalPort = 16443
)

. (Join-Path $PSScriptRoot "common.ps1")

$ruleExists = ((Invoke-GCloud -What "look up firewall rule" -Capture -AllowFail -Arguments @(
                "compute", "firewall-rules", "list", "--filter=name=$FirewallRule", "--format=value(name)")) -join "").Trim() -eq $FirewallRule

if ($Revoke) {
    if ($ruleExists) {
        Invoke-GCloud -What "delete firewall rule" -Arguments @("compute", "firewall-rules", "delete", $FirewallRule)
        Write-Host "Deleted firewall rule $FirewallRule."
    }
    if (Test-Path $Kubeconfig) {
        Invoke-Kubectl -What "delete public services" -AllowFail -Arguments @("delete", "service", "--ignore-not-found", "-n", "observability", "grafana-public")
        Invoke-Kubectl -What "delete public services" -AllowFail -Arguments @("delete", "service", "--ignore-not-found", "-n", "vigil", "payments-public")
    }
    Write-Host "Lab is private again." -ForegroundColor Green
    exit 0
}

Assert-ClusterReachable

if (-not $SourceIp) {
    $SourceIp = (Invoke-RestMethod -Uri "https://api.ipify.org" -TimeoutSec 10).ToString().Trim()
}
if ($SourceIp -notmatch '^\d{1,3}(\.\d{1,3}){3}$') { throw "Not an IPv4 address: '$SourceIp'. Pass -SourceIp." }

$ports = @()
$services = @()
if ($Targets -contains "grafana") {
    $ports += "tcp:$GrafanaNodePort"
    $services += @"
apiVersion: v1
kind: Service
metadata:
  name: grafana-public
  namespace: observability
  labels: { app.kubernetes.io/part-of: vigil-lab-expose }
spec:
  type: NodePort
  selector: { app.kubernetes.io/name: grafana, app.kubernetes.io/instance: kube-prometheus-stack }
  ports:
    - { name: http, port: 80, targetPort: 3000, nodePort: $GrafanaNodePort }
"@
}
if ($Targets -contains "api") {
    $ports += "tcp:$ApiNodePort"
    $services += @"
apiVersion: v1
kind: Service
metadata:
  name: payments-public
  namespace: vigil
  labels: { app.kubernetes.io/part-of: vigil-lab-expose }
spec:
  type: NodePort
  selector: { app.kubernetes.io/name: payments, app.kubernetes.io/part-of: vigil }
  ports:
    - { name: http, port: 8080, targetPort: http, nodePort: $ApiNodePort }
"@
}
Invoke-Kubectl -What "create NodePort services" -Arguments @("apply", "-f", "-") -InputText ($services -join "`n---`n")

$common = @("--source-ranges=$SourceIp/32", "--allow=$($ports -join ',')")
if ($ruleExists) {
    Invoke-GCloud -What "update firewall rule" -Arguments (@("compute", "firewall-rules", "update", $FirewallRule) + $common)
} else {
    Invoke-GCloud -What "create firewall rule" -Arguments (@("compute", "firewall-rules", "create", $FirewallRule,
            "--network=$Network", "--direction=INGRESS", "--priority=1000", "--target-tags=vigil-lab",
            "--description=Vigil lab demo access for one IP; remove with deploy/lab/expose.ps1 -Revoke") + $common)
}

$vm = Get-LabInstance
$ip = $vm.networkInterfaces[0].accessConfigs[0].natIP
Write-Host "Open to $SourceIp only:" -ForegroundColor Green
if ($Targets -contains "grafana") { Write-Host "  Grafana   http://${ip}:$GrafanaNodePort" }
if ($Targets -contains "api") { Write-Host "  API       http://${ip}:$ApiNodePort/accounts/demo" }
Write-Host "Close with .\deploy\lab\expose.ps1 -Revoke"
