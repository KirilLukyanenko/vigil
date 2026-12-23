<#
.SYNOPSIS
  Stops the lab VM and closes the API tunnel. The disk (cluster, images, data) is kept; only the disk is billed
  while stopped. Bring it back with up.ps1 in a couple of minutes.
#>
param(
    [string] $Project = $env:VIGIL_GCP_PROJECT,
    [string] $Zone = "europe-central2-a",
    [string] $Instance = "vigil-lab",
    [int] $LocalPort = 16443
)

. (Join-Path $PSScriptRoot "common.ps1")

Stop-LabTunnel
$vm = Get-LabInstance
if ($null -eq $vm) { Write-Host "$Instance does not exist; nothing to stop."; exit 0 }
if ($vm.status -in @("TERMINATED", "STOPPED")) { Write-Host "$Instance is already stopped."; exit 0 }

Write-Host "Stopping $Instance (was $($vm.status))..."
Invoke-GCloud -What "stop the lab VM" -Arguments @("compute", "instances", "stop", $Instance, "--zone=$Zone")
Write-Host "Stopped. Disk kept; start again with .\deploy\lab\up.ps1, delete everything with .\deploy\lab\destroy.ps1 -Confirm." -ForegroundColor Green
