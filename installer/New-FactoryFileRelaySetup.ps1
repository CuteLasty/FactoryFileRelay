[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidatePattern('^\d+\.\d+\.\d+$')] [string] $Version,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [Parameter(Mandatory)] [string] $RcloneArchive,
    [Parameter(Mandatory)] [ValidatePattern('^[a-fA-F0-9]{64}$')] [string] $RcloneSha256,
    [Parameter(Mandatory)] [string] $RcloneLicense,
    [Parameter(Mandatory)] [string] $WinSwExecutable,
    [Parameter(Mandatory)] [ValidatePattern('^[a-fA-F0-9]{64}$')] [string] $WinSwSha256,
    [Parameter(Mandatory)] [string] $WinSwLicense,
    [string] $Compiler = 'ISCC.exe'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$archive = (Get-Item -LiteralPath $RcloneArchive).FullName
$wrapper = (Get-Item -LiteralPath $WinSwExecutable).FullName
if ((Get-FileHash -LiteralPath $archive).Hash -ne $RcloneSha256 -or
    (Get-FileHash -LiteralPath $wrapper).Hash -ne $WinSwSha256) {
    throw 'Third-party artifact hash mismatch.'
}

$stage = (New-Item -ItemType Directory -Path (Join-Path $output ([guid]::NewGuid()))).FullName
$payload = (New-Item -ItemType Directory -Path (Join-Path $stage 'payload')).FullName
$rclone = Join-Path $payload 'rclone'
New-Item -ItemType Directory -Path $rclone | Out-Null
Expand-Archive -LiteralPath $archive -DestinationPath (Join-Path $stage 'rclone-source')
$binary = @(Get-ChildItem -LiteralPath (Join-Path $stage 'rclone-source') -Filter rclone.exe -File -Recurse)
if ($binary.Count -ne 1 -or $binary[0].Directory.Name -notmatch '^rclone-v.+-windows-amd64$') {
    throw 'Expected one official Windows amd64 rclone distribution.'
}
Copy-Item -LiteralPath $binary[0].FullName -Destination $rclone
Copy-Item -LiteralPath $RcloneLicense -Destination (Join-Path $rclone 'rclone-LICENSE.txt')
Copy-Item -LiteralPath $wrapper -Destination (Join-Path $rclone 'FactoryFileRelayRclone.exe')
Copy-Item -LiteralPath $WinSwLicense -Destination (Join-Path $rclone 'WinSW-LICENSE.txt')
@{ rclone = $binary[0].Directory.Name; rcloneSha256 = $RcloneSha256; winSwSha256 = $WinSwSha256 } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $payload 'dependencies.json')

& dotnet publish (Join-Path $root 'src\FactoryFileRelay') -c Release -r win-x64 --self-contained true -o (Join-Path $payload 'app')
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }
& dotnet publish (Join-Path $root 'src\FactoryFileRelay.Setup') -c Release -r win-x64 --self-contained true -o (Join-Path $payload 'setup')
if ($LASTEXITCODE -ne 0) { throw "Setup program publish failed ($LASTEXITCODE)." }
foreach ($script in 'Install-FactoryFileRelay.ps1', 'Manage-RelayServices.ps1', 'Apply-RelaySetup.ps1', 'Test-RelaySetup.ps1') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $script) -Destination $payload
}
Copy-Item -LiteralPath (Join-Path $root 'examples') -Destination $payload -Recurse
Copy-Item -LiteralPath (Join-Path $root 'docs\deployment.md') -Destination (Join-Path $payload 'DEPLOYMENT.md')
& $Compiler "/DPayload=$payload" "/DReleaseVersion=$Version" "/O$output" (Join-Path $PSScriptRoot 'FactoryFileRelay.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed ($LASTEXITCODE)." }
Get-FileHash -LiteralPath (Join-Path $output "FactoryFileRelay-$Version-win-x64-Setup.exe")
