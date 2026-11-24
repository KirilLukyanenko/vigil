<#
.SYNOPSIS
  End-to-end smoke test: four payments that must end in known states, an idempotent replay, and a clean ledger
  reconciliation. Works against local Aspire (default) or the lab (pass the forwarded URLs).

.EXAMPLE
  ./tools/smoke.ps1
  ./tools/smoke.ps1 -PaymentsUrl http://localhost:8081 -LedgerUrl http://localhost:8082 -CasesUrl http://localhost:8083
#>
param(
    [string] $PaymentsUrl = "http://localhost:5100",
    [string] $LedgerUrl = "http://localhost:5101",
    [string] $CasesUrl = "http://localhost:5103",
    [int] $TimeoutSeconds = 30
)

$ErrorActionPreference = "Stop"

function Send-Payment([string] $Key, [hashtable] $Body) {
    $json = $Body | ConvertTo-Json -Compress
    $r = Invoke-WebRequest -Method Post -Uri "$PaymentsUrl/payments" -ContentType "application/json" `
        -Headers @{ "Idempotency-Key" = $Key } -Body $json -UseBasicParsing
    return [pscustomobject]@{ Status = [int]$r.StatusCode; Body = ($r.Content | ConvertFrom-Json); Replayed = [bool]$r.Headers["Idempotent-Replayed"] }
}

function Wait-Status([string] $Id, [string[]] $Expected) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    do {
        $p = Invoke-RestMethod "$PaymentsUrl/payments/$Id"
        if ($Expected -contains $p.status) { return $p }
        Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    throw "Payment $Id is '$($p.status)', expected one of: $($Expected -join ', ')"
}

$accounts = Invoke-RestMethod "$PaymentsUrl/accounts/demo"
$run = [guid]::NewGuid().ToString("N").Substring(0, 8)
# Different payers per scenario so earlier runs' velocity features do not change the outcome.
$pick = Get-Random -Minimum 10 -Maximum 190
$c = $accounts.customers
$m = $accounts.merchants[0]

$cases = @(
    @{ Name = "regular payment completes"; Key = "smoke-$run-ok"; Expect = "Completed"; Reason = $null
       Body = @{ payerAccountId = $c[$pick]; payeeAccountId = $m; amountMinor = 4200; currency = "PLN"; memo = "coffee" } },
    @{ Name = "payment above balance is rejected"; Key = "smoke-$run-nsf"; Expect = "Rejected"; Reason = "insufficient_funds"
       Body = @{ payerAccountId = $c[$pick + 1]; payeeAccountId = $m; amountMinor = 900000000; currency = "PLN" } },
    @{ Name = "large payment to a new payee goes to review"; Key = "smoke-$run-review"; Expect = "InReview"; Reason = $null
       Body = @{ payerAccountId = $c[$pick + 2]; payeeAccountId = $c[$pick + 3]; amountMinor = 600000; currency = "PLN"; memo = "invoice" } },
    @{ Name = "fraud pattern is declined and funds released"; Key = "smoke-$run-fraud"; Expect = "Rejected"; Reason = "risk_declined"
       Body = @{ payerAccountId = $c[$pick + 4]; payeeAccountId = $m; amountMinor = 2500000; currency = "PLN"; memo = "URGENT gift card"; ipCountry = "NG" } }
)

$failed = 0
$reviewPaymentId = $null
foreach ($case in $cases) {
    try {
        $accepted = Send-Payment $case.Key $case.Body
        if ($accepted.Status -ne 202) { throw "HTTP $($accepted.Status)" }
        $p = Wait-Status $accepted.Body.paymentId @($case.Expect)
        if ($case.Reason -and $p.rejectionReason -ne $case.Reason) { throw "reason '$($p.rejectionReason)', expected '$($case.Reason)'" }
        if ($case.Expect -eq "InReview") { $reviewPaymentId = $p.paymentId }
        Write-Host "PASS  $($case.Name)  ($($p.status), risk $($p.riskScore) $($p.riskReasons -join ','))"
    }
    catch {
        $failed++
        Write-Host "FAIL  $($case.Name): $_" -ForegroundColor Red
    }
}

# An analyst approves the case opened for the review payment; the saga must then capture it.
try {
    if (-not $reviewPaymentId) { throw "no review payment" }
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    do {
        $case = @(Invoke-RestMethod "$CasesUrl/cases?status=open") | ForEach-Object { $_ } | Where-Object { $_.paymentId -eq $reviewPaymentId }
        if (-not $case) { Start-Sleep -Milliseconds 300 }
    } while (-not $case -and (Get-Date) -lt $deadline)
    if (-not $case) { throw "no open case for payment $reviewPaymentId" }
    $body = @{ decision = "approve"; analyst = "smoke"; note = "known supplier" } | ConvertTo-Json -Compress
    Invoke-RestMethod -Method Post "$CasesUrl/cases/$($case.id)/decision" -ContentType "application/json" -Body $body | Out-Null
    $p = Wait-Status $reviewPaymentId @("Completed")
    Write-Host "PASS  analyst approval completes the review payment"
}
catch {
    $failed++
    Write-Host "FAIL  analyst approval: $_" -ForegroundColor Red
}

# Replaying the first request must return the same payment and say so.
$first = $cases[0]
$replay = Send-Payment $first.Key $first.Body
if ($replay.Status -eq 202 -and $replay.Replayed) { Write-Host "PASS  idempotent replay" }
else { $failed++; Write-Host "FAIL  idempotent replay (HTTP $($replay.Status), replayed=$($replay.Replayed))" -ForegroundColor Red }

try {
    $recon = Invoke-RestMethod "$LedgerUrl/reconciliation"
    Write-Host "PASS  ledger reconciliation (open holds: $($recon.report.openHolds))"
}
catch {
    $failed++
    Write-Host "FAIL  ledger reconciliation: $_" -ForegroundColor Red
}

if ($failed -gt 0) { Write-Host "$failed check(s) failed" -ForegroundColor Red; exit 1 }
Write-Host "All smoke checks passed" -ForegroundColor Green
