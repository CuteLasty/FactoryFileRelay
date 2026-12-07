[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Receive', 'Upload')] [string] $Role,
    [Parameter(Mandatory)] [string] $Configuration,
    [Parameter(Mandatory)] [pscredential] $ServiceCredential,
    [Parameter(Mandatory)] [pscredential] $RcCredential,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_-]{0,79}$')] [string] $ServiceName = 'FactoryFileRelay',
    [string] $InstallDirectory = (Join-Path $env:ProgramFiles 'FactoryFileRelay'),
    [string] $UploadStateDirectory,
    [uri] $RcEndpoint = 'http://127.0.0.1:5572/',
    [ValidateRange(1, 86400)] [int] $PollSeconds = 60,
    [ValidateRange(1, 32)] [int] $MaxParallel = 1,
    [string] $CleanupTokenFile
)

#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'app'
if (-not (Test-Path -LiteralPath (Join-Path $source 'FactoryFileRelay.exe') -PathType Leaf)) {
    throw 'The published app directory is missing. Run this script from the installer package.'
}
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    throw "Service '$ServiceName' already exists."
}
$configurationFile = Get-Item -LiteralPath $Configuration
if ($configurationFile.PSIsContainer) { throw 'Configuration must be a YAML file.' }
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallDirectory)
if ($target.Contains('"') -or $configurationFile.FullName.Contains('"')) { throw 'Invalid installation or configuration path.' }
if (Test-Path -LiteralPath $target) { throw 'Choose a new installation directory.' }

$serviceEnvironment = @(
    "FFR_RC_USER=$($RcCredential.UserName)"
    "FFR_RC_PASSWORD=$($RcCredential.GetNetworkCredential().Password)"
)
if ([string]::IsNullOrWhiteSpace($RcCredential.UserName) -or $RcCredential.UserName.Contains(':') -or
    [string]::IsNullOrWhiteSpace($RcCredential.GetNetworkCredential().Password)) {
    throw 'Provide valid rclone RC credentials.'
}
if ($Role -eq 'Receive') {
    $worker = 'download-watch "{0}"' -f $configurationFile.FullName
    if ($CleanupTokenFile) {
        $tokenFile = Get-Item -LiteralPath $CleanupTokenFile
        if ($tokenFile.PSIsContainer) { throw 'CleanupTokenFile must be a file.' }
        $serviceEnvironment += "FFR_DRIVE_ACCESS_TOKEN_FILE=$($tokenFile.FullName)"
    }
} else {
    if (-not $UploadStateDirectory -or $CleanupTokenFile) {
        throw 'Upload requires UploadStateDirectory and accepts no CleanupTokenFile.'
    }
    $uploadState = Get-Item -LiteralPath $UploadStateDirectory
    if (-not $uploadState.PSIsContainer -or $uploadState.FullName.Contains('"')) {
        throw 'UploadStateDirectory must be an existing directory.'
    }
    if ($RcEndpoint.Scheme -ne 'http' -or -not $RcEndpoint.IsLoopback -or
        $RcEndpoint.UserInfo -or $RcEndpoint.AbsolutePath -ne '/' -or $RcEndpoint.Query -or $RcEndpoint.Fragment) {
        throw 'RcEndpoint must be a loopback HTTP root URL.'
    }
    $worker = 'upload-watch-all "{0}" "{1}" "{2}" {3} {4}' -f
        $RcEndpoint.AbsoluteUri, $configurationFile.FullName, $uploadState.FullName, $PollSeconds, $MaxParallel
}

# Register the service on demand so the operator can run the role preflight first.
New-Item -ItemType Directory -Path $target | Out-Null
Get-ChildItem -LiteralPath $source -Force | Copy-Item -Destination $target -Recurse -Force
$exe = Join-Path $target 'FactoryFileRelay.exe'
$command = '"{0}" windows-service {1} {2}' -f $exe, $ServiceName, $worker
$service = New-Service -Name $ServiceName -BinaryPathName $command -StartupType Manual -Credential $ServiceCredential
try {
    $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    New-ItemProperty -LiteralPath $key -Name Environment -PropertyType MultiString -Value $serviceEnvironment -Force | Out-Null
} catch {
    $service.Dispose()
    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "Remove the incomplete service '$ServiceName' before retrying." }
    throw
}
$service.Dispose()
"Installed '$ServiceName' in '$target'. Run the role preflight before starting the service."
