<#
  Shared helpers for the lab scripts. Dot-sourced by up/down/destroy/status/expose/install-platform/deploy-apps
  after their param() block, so $Project, $Zone, $Instance and $LocalPort come from the calling script.

  Written for Windows PowerShell 5.1 as well as PowerShell 7: no ternaries, no '??', no '&&'.
#>

$ErrorActionPreference = "Stop"
# Windows PowerShell 5.1 pipes text to native programs as ASCII by default; manifests and values are UTF-8.
$OutputEncoding = New-Object System.Text.UTF8Encoding $false

$LabDir = $PSScriptRoot

# The GCP project: -Project, or VIGIL_GCP_PROJECT, or the gitignored file deploy/lab/.project (one line).
$projectFile = Join-Path $LabDir ".project"
if (-not $Project -and (Test-Path $projectFile)) { $Project = (Get-Content $projectFile -TotalCount 1).Trim() }
if (-not $Project) { throw "Which GCP project? Pass -Project, set VIGIL_GCP_PROJECT, or write its id to deploy/lab/.project." }

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$KubeconfigPath = Join-Path $LabDir ".kubeconfig"
$PlatformDir = Join-Path $RepoRoot "deploy\platform"
$ChartsDir = Join-Path $RepoRoot "deploy\charts"

# Resolve programs by full path: a PowerShell function or alias with a similar name would otherwise shadow them.
function Resolve-Program([string] $Name) {
    $cmd = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $cmd) { throw "$Name is not installed or not on PATH." }
    return $cmd.Source
}

<#
  Runs a native program and fails on a non-zero exit code.
  gcloud and kubectl write progress and warnings to stderr; under ErrorActionPreference=Stop, Windows PowerShell 5.1
  turns redirected stderr into a terminating error, so the call runs with Continue and success is judged by the
  exit code only. With -Capture, stdout lines are returned and stderr is shown only when the call fails.
#>
function Invoke-Native {
    param(
        [Parameter(Mandatory)] [string] $Exe,
        [string[]] $Arguments = @(),
        [string] $What = "command",
        [switch] $Capture,
        [switch] $AllowFail,
        [string] $InputText
    )
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        if ($PSBoundParameters.ContainsKey("InputText")) {
            $raw = $InputText | & $Exe @Arguments 2>&1
        } else {
            $raw = & $Exe @Arguments 2>&1
        }
        $code = $LASTEXITCODE
    } finally { $ErrorActionPreference = $prev }

    $stdout = @($raw | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | ForEach-Object { "$_" })
    $stderr = @($raw | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] } | ForEach-Object { "$_" })
    $script:LastNativeExitCode = $code

    if ($code -ne 0) {
        if ($AllowFail) { if ($Capture) { return $stdout } else { return } }
        ($stderr + $stdout) | Select-Object -Last 30 | ForEach-Object { Write-Host "    $_" -ForegroundColor DarkGray }
        throw "Failed: $What (exit code $code)"
    }
    if ($Capture) { return $stdout }
    ($stdout + $stderr) | ForEach-Object { Write-Host "    $_" -ForegroundColor DarkGray }
}

$script:GcloudExe = $null
function Invoke-GCloud([string[]] $Arguments, [string] $What = "gcloud", [switch] $Capture, [switch] $AllowFail) {
    if (-not $script:GcloudExe) { $script:GcloudExe = Resolve-Program "gcloud" }
    Invoke-Native -Exe $script:GcloudExe -Arguments ($Arguments + "--project=$Project" + "--quiet") -What $What -Capture:$Capture -AllowFail:$AllowFail
}

function Get-SshArguments {
    $a = @("compute", "ssh", $Instance, "--zone=$Zone",
        # The VM is recreated by name, which changes its host key; gcloud authenticates the user, and the key
        # is stored per instance id, so strict checking would only block a fresh VM.
        "--strict-host-key-checking=no")
    if ($UseIap) { $a += "--tunnel-through-iap" }
    return $a
}

<#
  Runs a shell command on the lab VM. Keep commands free of double quotes: Windows PowerShell 5.1 does not escape
  them when passing arguments to native programs, and the command line falls apart.
#>
function Invoke-Lab([string] $Command, [string] $What = "command on the lab VM", [switch] $Capture, [switch] $AllowFail) {
    Invoke-GCloud -Arguments ((Get-SshArguments) + "--command=$Command") -What $What -Capture:$Capture -AllowFail:$AllowFail
}

# Returns the instance as an object, or $null when it does not exist.
function Get-LabInstance {
    $json = Invoke-GCloud -Arguments @("compute", "instances", "list", "--filter=name=$Instance AND zone:$Zone", "--format=json") -What "list instances" -Capture
    $list = ($json -join "`n") | ConvertFrom-Json
    if ($null -eq $list -or @($list).Count -eq 0) { return $null }
    return @($list)[0]
}

function Test-LocalPort([int] $Port) {
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $task = $client.ConnectAsync("127.0.0.1", $Port)
        return ($task.Wait(1000) -and $client.Connected)
    } catch { return $false } finally { $client.Dispose() }
}

# Every process of the tunnel (cmd -> python -> plink/ssh) carries the forward spec on its command line.
function Get-LabTunnelProcesses {
    $spec = "${LocalPort}:localhost:6443"
    @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($spec) -and $_.CommandLine.Contains($Instance) })
}

function Stop-LabTunnel {
    $procs = Get-LabTunnelProcesses
    foreach ($p in $procs) { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
    if ($procs.Count -gt 0) { Write-Host "Stopped the API tunnel on 127.0.0.1:$LocalPort." }
}

# Files with cluster credentials: readable by the current user only.
function Write-PrivateFile([string] $Path, [string] $Content) {
    [IO.File]::WriteAllText($Path, $Content, (New-Object System.Text.UTF8Encoding $false))
    icacls $Path /inheritance:r /grant:r "${env:USERNAME}:(F)" | Out-Null
}

# kubectl against the lab (or any cluster given by -Kubeconfig in the calling script).
$script:KubectlExe = $null
function Invoke-Kubectl([string[]] $Arguments, [string] $What = "kubectl", [switch] $Capture, [switch] $AllowFail, [string] $InputText) {
    if (-not $script:KubectlExe) { $script:KubectlExe = Resolve-Program "kubectl" }
    $params = @{ Exe = $script:KubectlExe; Arguments = (@("--kubeconfig=$Kubeconfig") + $Arguments); What = $What; Capture = $Capture; AllowFail = $AllowFail }
    if ($PSBoundParameters.ContainsKey("InputText")) { $params.InputText = $InputText }
    Invoke-Native @params
}

function Assert-ClusterReachable {
    if (-not (Test-Path $Kubeconfig)) { throw "No kubeconfig at $Kubeconfig. Run deploy\lab\up.ps1 first." }
    $ok = Invoke-Kubectl -Arguments @("get", "--raw=/readyz", "--request-timeout=10s") -Capture -AllowFail
    if ($script:LastNativeExitCode -ne 0 -or ($ok -join "") -notmatch "ok") {
        throw "The cluster does not answer through $Kubeconfig. Is the lab running and the tunnel open? Run deploy\lab\up.ps1."
    }
}

# Random credential without characters that need escaping in connection strings (; = , ' " \ and spaces).
function New-RandomSecret([int] $Length = 32) {
    $alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789".ToCharArray()
    # Rejection sampling: bytes above the largest multiple of the alphabet size are skipped, so no bias.
    $limit = 256 - (256 % $alphabet.Length)
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $sb = New-Object System.Text.StringBuilder
    $buf = New-Object byte[] 64
    try {
        while ($sb.Length -lt $Length) {
            $rng.GetBytes($buf)
            foreach ($b in $buf) {
                if ($b -lt $limit -and $sb.Length -lt $Length) { [void]$sb.Append($alphabet[$b % $alphabet.Length]) }
            }
        }
    } finally { $rng.Dispose() }
    $sb.ToString()
}
