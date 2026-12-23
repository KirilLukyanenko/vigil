<#
.SYNOPSIS
  Shows the lab VM state, uptime, the auto-stop deadline, the API tunnel and a rough cost estimate.

.DESCRIPTION
  The cost is an estimate from list prices (Cloud Billing Catalog API, europe-central2, read 2026-11-24):
    Spot E2 vCPU       $0.013380 per hour     (SKU "Spot Preemptible E2 Instance Core running in Warsaw")
    Spot E2 memory     $0.001796 per GB-hour  (SKU "Spot Preemptible E2 Instance Ram running in Warsaw")
    External IPv4      $0.0025 per hour on a spot VM, while running
    pd-balanced        $0.13 per GB-month, billed whether the VM runs or not
  e2-standard-8 (8 vCPU, 32 GB) is therefore about $0.167 per running hour. Spot prices change; pass the
  -*Price parameters to override. "Today" counts the current or last session only (since local midnight):
  earlier start/stop cycles of the same day are not in the instance record.
#>
param(
    [string] $Project = $env:VIGIL_GCP_PROJECT,
    [string] $Zone = "europe-central2-a",
    [string] $Instance = "vigil-lab",
    [int] $LocalPort = 16443,
    [double] $VcpuHourPrice = 0.013380,
    [double] $GbHourPrice = 0.001796,
    [double] $IpHourPrice = 0.0025,
    [double] $DiskGbMonthPrice = 0.13
)

. (Join-Path $PSScriptRoot "common.ps1")

$vm = Get-LabInstance
if ($null -eq $vm) { Write-Host "$Instance does not exist in $Project/$Zone. Create it with .\deploy\lab\up.ps1."; exit 0 }

$machineType = ($vm.machineType -split "/")[-1]
$mt = (Invoke-GCloud -What "describe machine type" -Capture -Arguments @(
        "compute", "machine-types", "describe", $machineType, "--zone=$Zone", "--format=json")) -join "`n" | ConvertFrom-Json
$memGb = [math]::Round($mt.memoryMb / 1024, 1)
$hourly = $mt.guestCpus * $VcpuHourPrice + $memGb * $GbHourPrice + $IpHourPrice
$diskGb = 0
foreach ($d in $vm.disks) { $diskGb += [int]$d.diskSizeGb }
$diskMonthly = $diskGb * $DiskGbMonthPrice

$now = Get-Date
$midnight = $now.Date
$started = $null; $stopped = $null
if ($vm.lastStartTimestamp) { $started = [DateTimeOffset]::Parse($vm.lastStartTimestamp).LocalDateTime }
if ($vm.lastStopTimestamp) { $stopped = [DateTimeOffset]::Parse($vm.lastStopTimestamp).LocalDateTime }
# A VM that was never stopped may have no lastStartTimestamp yet.
if (-not $started -and $vm.creationTimestamp) { $started = [DateTimeOffset]::Parse($vm.creationTimestamp).LocalDateTime }

$todayHours = 0.0
if ($vm.status -eq "RUNNING" -and $started) {
    $from = $started; if ($from -lt $midnight) { $from = $midnight }
    $todayHours = ($now - $from).TotalHours
} elseif ($stopped -and $stopped -ge $midnight -and $started -and $started -lt $stopped) {
    $from = $started; if ($from -lt $midnight) { $from = $midnight }
    $todayHours = ($stopped - $from).TotalHours
}

Write-Host "Instance     $Instance ($machineType, $($vm.scheduling.provisioningModel), $Zone)"
Write-Host "State        $($vm.status)"
if ($vm.status -eq "RUNNING" -and $started) {
    $up = $now - $started
    Write-Host ("Uptime       {0}h {1:D2}m (since {2:yyyy-MM-dd HH:mm})" -f [int][math]::Floor($up.TotalHours), $up.Minutes, $started)
    $ip = $vm.networkInterfaces[0].accessConfigs[0].natIP
    if ($ip) { Write-Host "External IP  $ip (SSH only; nothing else is open unless expose.ps1 ran)" }

    $remote = Invoke-Lab -What "read auto-stop settings" -Capture -AllowFail `
        -Command "cat /etc/vigil/autostop-hours; cat /etc/vigil/keep-alive-until 2>/dev/null || echo none"
    if ($remote.Count -ge 2) {
        $limitHours = [int]$remote[0].Trim()
        $keep = $remote[1].Trim()
        $byUptime = $started.AddHours($limitHours)
        $stopAt = $byUptime
        if ($keep -ne "none") {
            $keepAt = [DateTimeOffset]::Parse($keep).LocalDateTime
            if ($keepAt -gt $stopAt) { $stopAt = $keepAt }
        }
        Write-Host ("Auto-stop    around {0:HH:mm} (uptime limit {1}h, keep-alive {2}; checked every 5 min)" -f $stopAt, $limitHours, $keep)
    }
} elseif ($stopped) {
    Write-Host ("Stopped at   {0:yyyy-MM-dd HH:mm}" -f $stopped)
}

$tunnel = "closed"
if ((Get-LabTunnelProcesses).Count -gt 0 -and (Test-LocalPort $LocalPort)) { $tunnel = "open on 127.0.0.1:$LocalPort" }
Write-Host "API tunnel   $tunnel"
Write-Host ""
Write-Host ("Cost         ~`${0:N3}/h while running ({1} vCPU, {2} GB, spot) + disk {3} GB ~`${4:N2}/month" -f $hourly, $mt.guestCpus, $memGb, $diskGb, $diskMonthly)
Write-Host ("Today        {0:N1} h running in the current/last session ~`${1:N2} (+ disk ~`${2:N2}/day)" -f $todayHours, ($todayHours * $hourly), ($diskMonthly / 30))
