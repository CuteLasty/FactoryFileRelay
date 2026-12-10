[CmdletBinding()]
param([Parameter(Mandatory)] [string] $DeploymentDirectory)

$ErrorActionPreference = 'Stop'
$result = Join-Path $DeploymentDirectory 'preflight.result'
$outcome = 17
$checks = @()
try {
    if ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value -ne 'S-1-5-18') { throw 'Unexpected account.' }
    $details = Get-Content -LiteralPath (Join-Path $DeploymentDirectory 'preflight.json') -Raw | ConvertFrom-Json
    $yamlName = if ($details.Role -eq 'Upload') { 'scan.yaml' } else { 'receive.yaml' }
    $configuration = Join-Path $DeploymentDirectory $yamlName
    $state = Join-Path $DeploymentDirectory 'state'
    $exe = Join-Path $PSScriptRoot 'app\FactoryFileRelay.exe'
    $rc = Get-ItemPropertyValue 'HKLM:\SYSTEM\CurrentControlSet\Services\FactoryFileRelay' -Name Environment
    foreach ($entry in $rc) {
        $name, $value = $entry -split '=', 2
        if ($name -in 'FFR_RC_USER', 'FFR_RC_PASSWORD') {
            [Environment]::SetEnvironmentVariable($name, $value)
        }
    }
    # Windows PowerShell can treat native stderr as a PowerShell error. Classify the exit code explicitly.
    $ErrorActionPreference = 'Continue'
    try {
        $outcome = 15
        & $exe state-check $state *> $null
        if ($LASTEXITCODE -ne 0) { throw 'State check failed.' }
        $outcome = 16
        $lines = if ($details.Role -eq 'Upload') {
            & $exe service-check upload 'http://127.0.0.1:5572/' $configuration $state 2>$null
        } else {
            & $exe service-check receive $configuration 2>$null
        }
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = 'Stop'
    }
    $checks = @(foreach ($line in $lines) {
        try { $entry = $line | ConvertFrom-Json } catch { continue }
        if ($entry.check -cin 'stateWrite', 'logFiles', 'localRead', 'localWrite', 'remoteList', 'cleanupCredential' -and
            $entry.failure -cmatch '\A[A-Za-z][A-Za-z0-9]{0,79}\z') {
            $item = @{ check = $entry.check; failure = $entry.failure }
            if ($entry.taskId -cmatch '\A[A-Za-z0-9_-]{1,128}\z') { $item.taskId = $entry.taskId }
            $item
        }
    })
    $outcome = switch ($code) {
        0 { 0 }
        3 { 15 }
        4 {
            if ($checks.check -contains 'stateWrite' -or $checks.check -contains 'logFiles') { 15 }
            elseif ($checks.check -contains 'localRead' -or $checks.check -contains 'localWrite') { 18 }
            elseif ($checks.check -contains 'remoteList') { 19 }
            else { 16 }
        }
        default { 16 }
    }
} catch {
    # The current step code is sufficient; do not persist raw errors or paths.
}
[IO.File]::WriteAllText((Join-Path $DeploymentDirectory 'preflight-diagnostics.json'),
    (ConvertTo-Json -InputObject @{ code = $outcome; failures = $checks } -Depth 4))
[IO.File]::WriteAllText("$result.tmp", [string]$outcome)
[IO.File]::Move("$result.tmp", $result)
exit $outcome
