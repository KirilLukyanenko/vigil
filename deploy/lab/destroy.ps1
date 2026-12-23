<#
.SYNOPSIS
  Deletes the lab VM and its disk: the cluster, Kafka data, databases and metrics are gone. up.ps1 rebuilds the
  VM from this repository; install-platform.ps1 and deploy-apps.ps1 rebuild the rest.

.DESCRIPTION
  Refuses to run without -Confirm. Also removes the expose firewall rule (if expose.ps1 created one) and the
  local kubeconfig. Nothing else in the project is touched.

.EXAMPLE
  .\deploy\lab\destroy.ps1 -Confirm
#>
param(
    # Required: this deletes data that cannot be recovered.
    [switch] $Confirm,
    [string] $Project = $env:VIGIL_GCP_PROJECT,
    [string] $Zone = "europe-central2-a",
    [string] $Instance = "vigil-lab",
    [string] $FirewallRule = "vigil-lab-expose",
    [int] $LocalPort = 16443
)

. (Join-Path $PSScriptRoot "common.ps1")

if (-not $Confirm) {
    Write-Host "This deletes $Instance in $Project/$Zone together with its disk (cluster, Kafka, Postgres, metrics)." -ForegroundColor Yellow
    Write-Host "To stop it and keep the data, run .\deploy\lab\down.ps1. To delete, run again with -Confirm."
    exit 1
}

Stop-LabTunnel
$vm = Get-LabInstance
if ($null -ne $vm) {
    Write-Host "Deleting $Instance and its boot disk..."
    Invoke-GCloud -What "delete the lab VM" -Arguments @("compute", "instances", "delete", $Instance, "--zone=$Zone", "--delete-disks=all")
} else {
    Write-Host "$Instance does not exist."
}

$rule = Invoke-GCloud -What "look up the expose firewall rule" -Capture -AllowFail `
    -Arguments @("compute", "firewall-rules", "list", "--filter=name=$FirewallRule", "--format=value(name)")
if (($rule -join "").Trim() -eq $FirewallRule) {
    Invoke-GCloud -What "delete the expose firewall rule" -Arguments @("compute", "firewall-rules", "delete", $FirewallRule)
    Write-Host "Deleted firewall rule $FirewallRule."
}

if (Test-Path $KubeconfigPath) { Remove-Item $KubeconfigPath -Force }
Write-Host "Lab destroyed. Rebuild with .\deploy\lab\up.ps1." -ForegroundColor Green
