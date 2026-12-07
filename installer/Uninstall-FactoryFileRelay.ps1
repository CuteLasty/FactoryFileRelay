[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_-]{0,79}$')] [string] $ServiceName = 'FactoryFileRelay'
)

#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$service = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
if (-not $service -or $service.PathName -notmatch '(?i)^"[^"]+\\FactoryFileRelay\.exe" windows-service ') {
    throw "FactoryFileRelay service '$ServiceName' was not found."
}
if ($PSCmdlet.ShouldProcess($ServiceName, 'Stop and delete FactoryFileRelay service')) {
    Stop-Service -Name $ServiceName
    & sc.exe delete $ServiceName
    if ($LASTEXITCODE -ne 0) { throw "Service deletion failed ($LASTEXITCODE)." }
}
