[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = New-Item -ItemType Directory -Path $OutputDirectory -Force
$archive = Join-Path $output.FullName 'FactoryFileRelay-win-x64.zip'
if (Test-Path -LiteralPath $archive) { throw 'The installer archive already exists.' }
$staging = Join-Path $output.FullName ('FactoryFileRelay-package-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging | Out-Null

& dotnet publish (Join-Path $root 'src\FactoryFileRelay') -c Release -r win-x64 --self-contained true -o (Join-Path $staging 'app')
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }
foreach ($file in 'Install-FactoryFileRelay.ps1', 'Uninstall-FactoryFileRelay.ps1') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $staging
}
Copy-Item -LiteralPath (Join-Path $root 'examples') -Destination $staging -Recurse
Copy-Item -LiteralPath (Join-Path $root 'docs\deployment.md') -Destination (Join-Path $staging 'DEPLOYMENT.md')
& tar.exe -a -cf $archive -C $staging .
if ($LASTEXITCODE -ne 0) { throw "Archive creation failed ($LASTEXITCODE)." }
Get-FileHash -LiteralPath $archive -Algorithm SHA256
