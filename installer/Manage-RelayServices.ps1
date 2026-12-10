#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)] [ValidateSet('Stop', 'Remove')] [string] $Action)

$ErrorActionPreference = 'Stop'
$expected = [ordered]@{
    FactoryFileRelay = '"' + (Join-Path $PSScriptRoot 'app\FactoryFileRelay.exe') + '" windows-service FactoryFileRelay '
    FactoryFileRelayRclone = '"' + (Join-Path $PSScriptRoot 'rclone\FactoryFileRelayRclone.exe') + '"'
}
$owned = @(
    foreach ($name in $expected.Keys) {
        $service = Get-CimInstance Win32_Service -Filter "Name='$name'"
        if ($service) {
            $path = $expected[$name]
            $matchesPath = if ($name -eq 'FactoryFileRelay') {
                $service.PathName.StartsWith($path, [StringComparison]::OrdinalIgnoreCase)
            } else {
                $service.PathName -eq $path
            }
            if (-not $matchesPath) { throw "Service name collision: $name." }
            $name
        }
    }
)
foreach ($name in $owned) {
    $service = Get-Service -Name $name
    if ($service.Status -ne 'Stopped') {
        $service.Stop()
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(130))
    }
}
if ($Action -eq 'Remove') {
    foreach ($name in $owned) {
        & sc.exe delete $name | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Unable to remove $name." }
    }
}
