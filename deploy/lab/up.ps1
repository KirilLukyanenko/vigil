<#
.SYNOPSIS
  Brings the Vigil lab up: creates or starts the spot VM, waits for k3s, fetches the kubeconfig and opens a
  private tunnel to the Kubernetes API. Safe to run again at any time.

.DESCRIPTION
  - VM missing: creates it (spot, Ubuntu 24.04, k3s installed by startup.sh on first boot).
  - VM stopped (by down.ps1, the auto-stop timer or spot preemption): starts it. Cluster state lives on the disk.
  - VM running: only refreshes the keep-alive deadline, the kubeconfig and the tunnel.

  The Kubernetes API is never published. The GCP firewall has no rule for 6443 and the VM drops it on its VPC
  interface (startup.sh); kubectl reaches it through `gcloud compute ssh -- -L` (plain SSH, or IAP with -UseIap).

  Auto-stop: the VM powers itself off after -AutoStopHours of uptime (fixed when the VM is created) unless the
  keep-alive deadline is later. Each run of this script sets the deadline to now + -Hours.

.EXAMPLE
  .\deploy\lab\up.ps1                # up for at least 4 hours from now
  .\deploy\lab\up.ps1 -Hours 8       # a long session
  .\deploy\lab\up.ps1 -UseIap        # SSH through Identity-Aware Proxy instead of the VM's public IP
#>
param(
    # Keep the VM up for at least this many hours from now (keep-alive deadline read by the auto-stop timer).
    [ValidateRange(1, 24)] [int] $Hours = 4,
    [string] $Project = $env:VIGIL_GCP_PROJECT,
    [string] $Zone = "europe-central2-a",
    [string] $Instance = "vigil-lab",
    # 8 vCPU / 32 GB fits Kafka x3, Postgres, the Grafana stack and the services with headroom.
    [string] $MachineType = "e2-standard-8",
    [ValidateRange(30, 500)] [int] $DiskGb = 60,
    # Pinned k3s. Kubernetes 1.36 is inside the support window of every operator here:
    # CloudNativePG 1.30 (1.34-1.36), KEDA 2.21 (1.34-1.36), Strimzi 1.3 (1.32+). Checked 2026-11-24.
    [string] $K3sVersion = "v1.36.6+k3s1",
    # Uptime after which the VM powers itself off unless the keep-alive deadline is later. Applied at creation;
    # to change it later: gcloud compute instances add-metadata vigil-lab --metadata=vigil-autostop-hours=N
    [ValidateRange(1, 24)] [int] $AutoStopHours = 4,
    # Local port of the API tunnel. Not 6443, so it does not clash with Docker Desktop's Kubernetes.
    [int] $LocalPort = 16443,
    [switch] $UseIap,
    [switch] $NoTunnel
)

. (Join-Path $PSScriptRoot "common.ps1")
$Kubeconfig = $KubeconfigPath
$startupScript = Join-Path $LabDir "startup.sh"
$metadata = "vigil-k3s-version=$K3sVersion,vigil-autostop-hours=$AutoStopHours"

# --- 1. VM -----------------------------------------------------------------------------------------------------------
$vm = Get-LabInstance
if ($null -eq $vm) {
    Write-Host "Creating $Instance ($MachineType, spot, ${DiskGb} GB) in $Zone..."
    Invoke-GCloud -What "create the lab VM" -Arguments @(
        "compute", "instances", "create", $Instance,
        "--zone=$Zone",
        "--machine-type=$MachineType",
        # Spot: a fraction of the on-demand price. Preemption or the auto-stop timer stops the VM (disk kept).
        "--provisioning-model=SPOT",
        "--instance-termination-action=STOP",
        "--image-family=ubuntu-2404-lts-amd64",
        "--image-project=ubuntu-os-cloud",
        "--boot-disk-size=${DiskGb}GB",
        "--boot-disk-type=pd-balanced",
        "--shielded-secure-boot", "--shielded-vtpm", "--shielded-integrity-monitoring",
        # No service account: nothing on the VM needs Google APIs, so a compromised pod finds no token in the
        # metadata server. Secrets are read on the laptop (deploy-apps.ps1) and pushed as Kubernetes Secrets.
        "--no-service-account", "--no-scopes",
        "--labels=app=vigil",
        "--tags=vigil-lab",
        "--metadata-from-file=startup-script=$startupScript",
        "--metadata=$metadata"
    )
} else {
    # Keep the VM in step with the repository: a changed startup.sh or k3s version applies on this boot.
    Invoke-GCloud -What "update VM metadata" -Arguments @(
        "compute", "instances", "add-metadata", $Instance, "--zone=$Zone",
        "--metadata-from-file=startup-script=$startupScript", "--metadata=vigil-k3s-version=$K3sVersion")
    $status = $vm.status
    for ($i = 0; $status -in @("STOPPING", "SUSPENDING", "PROVISIONING", "STAGING") -and $i -lt 36; $i++) {
        Write-Host "  $Instance is $status, waiting..."
        Start-Sleep -Seconds 5
        $status = (Get-LabInstance).status
    }
    if ($status -in @("TERMINATED", "STOPPED", "SUSPENDED")) {
        Write-Host "Starting $Instance (was $status)..."
        $verb = "start"
        if ($status -eq "SUSPENDED") { $verb = "resume" }
        Invoke-GCloud -What "start the lab VM (spot capacity can be short: retry later or pass -Zone europe-central2-b)" `
            -Arguments @("compute", "instances", $verb, $Instance, "--zone=$Zone")
    } elseif ($status -ne "RUNNING") {
        throw "$Instance is in state $status; check it in the console."
    } else {
        Write-Host "$Instance is already running."
    }
}

# --- 2. Wait for k3s (startup.sh touches /run/vigil/ready, which a reboot clears) -----------------------------------
Write-Host "Waiting for k3s on $Instance (first boot installs it, about 2-3 minutes)..."
$deadline = (Get-Date).AddMinutes(15)
$ready = $false
while (-not $ready) {
    $answer = Invoke-Lab -Command "test -f /run/vigil/ready && echo VIGIL_READY || echo VIGIL_WAIT" -Capture -AllowFail
    if (($answer -join " ") -match "VIGIL_READY") { $ready = $true; break }
    if ((Get-Date) -gt $deadline) {
        throw "k3s is not ready after 15 minutes. Look at the boot log: gcloud compute ssh $Instance --zone=$Zone --project=$Project --command='sudo journalctl -u google-startup-scripts -n 80'"
    }
    Start-Sleep -Seconds 10
}
Write-Host "k3s is ready."

# --- 3. Keep-alive deadline ------------------------------------------------------------------------------------------
$until = Invoke-Lab -What "set keep-alive" -Capture -Command "date -u -d '+$Hours hours' --iso-8601=seconds | sudo tee /etc/vigil/keep-alive-until"
Write-Host "Keep-alive until $(($until | Select-Object -Last 1).Trim()) (UTC); auto-stop checks every 5 minutes after that."

# --- 4. Kubeconfig ---------------------------------------------------------------------------------------------------
$raw = Invoke-Lab -What "read kubeconfig" -Capture -Command "sudo cat /etc/rancher/k3s/k3s.yaml"
$text = ($raw -join "`n")
if ($text -notmatch "client-key-data") { throw "Unexpected kubeconfig from the VM." }
$text = $text.Replace("https://127.0.0.1:6443", "https://127.0.0.1:$LocalPort")
# k3s names everything "default"; a distinct name keeps it apart when merged with other kubeconfigs.
$text = [regex]::Replace($text, "(?m)^(\s*(?:- )?(?:name|cluster|user|current-context): )default\s*$", '${1}vigil-lab')
Write-PrivateFile -Path $Kubeconfig -Content ($text.TrimEnd() + "`n")
Write-Host "Kubeconfig written to $Kubeconfig (cluster-admin; readable by you only; gitignored)."

# --- 5. Tunnel -------------------------------------------------------------------------------------------------------
if (-not $NoTunnel) {
    $alive = (Get-LabTunnelProcesses).Count -gt 0 -and (Test-LocalPort $LocalPort)
    if ($alive) {
        $probe = Invoke-Kubectl -Arguments @("get", "--raw=/readyz", "--request-timeout=5s") -Capture -AllowFail
        $alive = ($probe -join "") -match "ok"
    }
    if (-not $alive) {
        Stop-LabTunnel
        if (Test-LocalPort $LocalPort) { throw "Port $LocalPort is taken by another program. Pass -LocalPort." }
        if (-not $script:GcloudExe) { $script:GcloudExe = Resolve-Program "gcloud" }
        $tunnelArgs = (Get-SshArguments) + @("--project=$Project", "--quiet", "--", "-N", "-L", "${LocalPort}:localhost:6443")
        Start-Process -FilePath $script:GcloudExe -ArgumentList $tunnelArgs -WindowStyle Hidden | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while (-not (Test-LocalPort $LocalPort)) {
            if ((Get-Date) -gt $deadline) { throw "The SSH tunnel did not open on 127.0.0.1:$LocalPort within 60 s." }
            Start-Sleep -Seconds 2
        }
    }
    Assert-ClusterReachable
    Write-Host "API tunnel: 127.0.0.1:$LocalPort -> ${Instance}:6443 (stops with down.ps1, or when this laptop sleeps; rerun up.ps1)."
}

Write-Host ""
Write-Host "Lab is up. Use kubectl in this shell with:" -ForegroundColor Green
Write-Host "  `$env:KUBECONFIG = '$Kubeconfig'"
Write-Host "  kubectl get nodes"
Write-Host "Next: .\deploy\lab\install-platform.ps1, then .\deploy\lab\deploy-apps.ps1. Stop with .\deploy\lab\down.ps1."
