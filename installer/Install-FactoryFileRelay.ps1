[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Receive', 'Upload')] [string] $Role,
    [Parameter(Mandatory)] [string] $Configuration,
    [pscredential] $ServiceCredential,
    [Parameter(Mandatory)] [pscredential] $RcCredential,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_-]{0,79}$')] [string] $ServiceName = 'FactoryFileRelay',
    [string] $InstallDirectory = (Join-Path $env:ProgramFiles 'FactoryFileRelay'),
    [string] $UploadStateDirectory,
    [uri] $RcEndpoint = 'http://127.0.0.1:5572/',
    [ValidateRange(1, 86400)] [int] $PollSeconds = 60,
    [ValidateRange(1, 32)] [int] $MaxParallel = 1,
    [string] $CleanupTokenFile,
    [string] $BundledRcloneConfig,
    [switch] $LocalSystem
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
$bundled = [bool]$BundledRcloneConfig
if (($LocalSystem -and (-not $bundled -or $ServiceCredential)) -or
    (-not $LocalSystem -and -not $ServiceCredential)) {
    throw 'Provide a service credential or explicitly select LocalSystem with bundled rclone.'
}
if ($bundled) {
    if ($ServiceName -ne 'FactoryFileRelay' -or $target -ne $PSScriptRoot) {
        throw 'For the Setup package use the default service name and specify the Setup directory as InstallDirectory.'
    }
    $wrapper = Join-Path $target 'rclone\FactoryFileRelayRclone.exe'
    $rcloneConfig = Get-Item -LiteralPath $BundledRcloneConfig
    if (-not (Test-Path -LiteralPath $wrapper -PathType Leaf) -or $rcloneConfig.PSIsContainer) {
        throw 'The bundled service wrapper or rclone configuration is missing.'
    }
    if (Get-Service -Name FactoryFileRelayRclone -ErrorAction SilentlyContinue) {
        throw 'Service FactoryFileRelayRclone already exists.'
    }
    if ($RcEndpoint.AbsoluteUri -ne 'http://127.0.0.1:5572/') {
        throw 'The bundled RC uses http://127.0.0.1:5572/.'
    }
} elseif (Test-Path -LiteralPath $target) { throw 'Choose a new installation directory.' }

$serviceEnvironment = @(
    "FFR_RC_USER=$($RcCredential.UserName)"
    "FFR_RC_PASSWORD=$($RcCredential.GetNetworkCredential().Password)"
)
if ([string]::IsNullOrWhiteSpace($RcCredential.UserName) -or $RcCredential.UserName -match '[:\x00-\x1f]' -or
    $RcCredential.GetNetworkCredential().Password -match '[\x00-\x1f]' -or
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
$serviceParameters = @{}
$accountParameters = @{}
if (-not $LocalSystem) { $accountParameters.Credential = $ServiceCredential }
if ($bundled) {
    $exe = Join-Path $source 'FactoryFileRelay.exe'
    $serviceParameters.DependsOn = 'FactoryFileRelayRclone'
} else {
    New-Item -ItemType Directory -Path $target | Out-Null
    Get-ChildItem -LiteralPath $source -Force | Copy-Item -Destination $target -Recurse -Force
    $exe = Join-Path $target 'FactoryFileRelay.exe'
}
$command = '"{0}" windows-service {1} {2}' -f $exe, $ServiceName, $worker
$created = @()
try {
    if ($bundled) {
        if (Get-NetTCPConnection -LocalPort 5572 -State Listen -ErrorAction SilentlyContinue) {
            throw 'TCP port 5572 is already in use.'
        }
        @'
<service>
  <id>FactoryFileRelayRclone</id>
  <name>FactoryFileRelay rclone</name>
  <executable>%BASE%\rclone.exe</executable>
  <arguments>rcd --rc-addr 127.0.0.1:5572</arguments>
  <log mode="none"/>
</service>
'@ | Set-Content -LiteralPath ([IO.Path]::ChangeExtension($wrapper, '.xml')) -Encoding UTF8
        $rcService = New-Service -Name FactoryFileRelayRclone -BinaryPathName ('"{0}"' -f $wrapper) -StartupType Manual @accountParameters
        $created += 'FactoryFileRelayRclone'
        $rcService.Dispose()
        $rcKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\FactoryFileRelayRclone'
        $rcEnvironment = @(
            "RCLONE_CONFIG=$($rcloneConfig.FullName)"
            "RCLONE_RC_USER=$($RcCredential.UserName)"
            "RCLONE_RC_PASS=$($RcCredential.GetNetworkCredential().Password)"
        )
        New-ItemProperty -LiteralPath $rcKey -Name Environment -PropertyType MultiString -Value $rcEnvironment -Force | Out-Null
    }
    $service = New-Service -Name $ServiceName -BinaryPathName $command -StartupType Manual @accountParameters @serviceParameters
    $created += $ServiceName
    $service.Dispose()
    $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    New-ItemProperty -LiteralPath $key -Name Environment -PropertyType MultiString -Value $serviceEnvironment -Force | Out-Null
} catch {
    [array]::Reverse($created)
    foreach ($name in $created) {
        & sc.exe delete $name | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning "Remove the incomplete service '$name' before retrying." }
    }
    throw
}
"Installed '$ServiceName' in '$target'. Run the role preflight before starting the service."
