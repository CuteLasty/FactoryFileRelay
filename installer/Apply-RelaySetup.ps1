#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $RequestPath)

$ErrorActionPreference = 'Stop'
$stage = 11
$registered = $false
$completed = $false
$taskName = $null
$deployment = $null
$lock = [Threading.Mutex]::new($false, 'Global\FactoryFileRelay.Provisioning')
$locked = $false
try {
    try { $locked = $lock.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { exit 14 }
    if (Get-Service -Name FactoryFileRelay, FactoryFileRelayRclone -ErrorAction SilentlyContinue) { exit 10 }

    $request = Get-Content -LiteralPath $RequestPath -Raw | ConvertFrom-Json
    if ($request.Role -cnotin 'Upload', 'Receive' -or
        -not (Test-Path -LiteralPath ([string]$request.RcloneConfig) -PathType Leaf)) { exit 11 }
    $deployment = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) ("FactoryFileRelay-" + [guid]::NewGuid().ToString('N'))
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($sid), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $acl.AddAccessRule($rule)
    }
    [IO.Directory]::CreateDirectory($deployment, $acl) | Out-Null
    $state = (New-Item -ItemType Directory -Path (Join-Path $deployment 'state')).FullName
    $rcConfig = Join-Path $deployment 'rclone.conf'
    $yamlName = if ($request.Role -eq 'Upload') { 'scan.yaml' } else { 'receive.yaml' }
    $yaml = Join-Path $deployment $yamlName
    [IO.File]::Copy([string]$request.RcloneConfig, $rcConfig)

    if ($request.TaskConfiguration) {
        [IO.File]::Copy([string]$request.TaskConfiguration, $yaml)
    } else {
        $local = [string]$request.LocalDirectory
        $folder = [string]$request.DriveFolder
        if ($local -notmatch '^(?:[A-Za-z]:[\\/]|\\\\[^\\]+\\[^\\]+)' -or
            -not (Test-Path -LiteralPath $local -PathType Container) -or
            $request.Remote -cnotmatch '\A[A-Za-z0-9_-]+\z' -or $folder -match '[:\\\x00-\x1f]' -or
            @($folder.Split('/') | Where-Object { -not $_.Trim() -or $_ -in '.', '..' -or $_ -match '[. ]$' }).Count -gt 0) {
            exit 11
        }
        $member = @{ taskId = 'relay'; driveFolder = ('{0}:{1}' -f $request.Remote, $folder) }
        $document = @{ tasks = @($member); rollingLog = @{ maxBytes = 1048576; retainedFiles = 5 } }
        if ($request.Role -eq 'Upload') {
            $member.sourceRoot = $local
        } else {
            $member.destinationRoot = $local
            $member.collision = 'rename'
            $document.rcEndpoint = 'http://127.0.0.1:5572/'
            $document.stateDirectory = $state
            $document.pollSeconds = 60
        }
        # JSON flow syntax is also valid YAML.
        [IO.File]::WriteAllText($yaml, (ConvertTo-Json -InputObject $document -Depth 8))
    }
    $bytes = New-Object byte[] 32
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($bytes) } finally { $random.Dispose() }
    $credential = [pscredential]::new('factory-file-relay',
        (ConvertTo-SecureString ([Convert]::ToBase64String($bytes)) -AsPlainText -Force))
    $parameters = @{
        Role = $request.Role; Configuration = $yaml; RcCredential = $credential
        InstallDirectory = $PSScriptRoot; BundledRcloneConfig = $rcConfig; LocalSystem = $true
    }
    if ($request.Role -eq 'Upload') { $parameters.UploadStateDirectory = $state }
    $stage = 12
    & (Join-Path $PSScriptRoot 'Install-FactoryFileRelay.ps1') @parameters | Out-Null
    $registered = $true
    Start-Service FactoryFileRelayRclone

    $stage = 13
    $pair = '{0}:{1}' -f $credential.UserName, $credential.GetNetworkCredential().Password
    $auth = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($pair))
    $ready = $false
    for ($attempt = 0; $attempt -lt 20 -and -not $ready; $attempt++) {
        try {
            $reply = Invoke-RestMethod -UseBasicParsing -Method Post -Uri 'http://127.0.0.1:5572/core/version' -Headers @{ Authorization = "Basic $auth" } -TimeoutSec 2
            $ready = [bool]$reply.version
        } catch { Start-Sleep -Milliseconds 500 }
    }
    if (-not $ready) { exit 13 }
    $stage = 17
    [IO.File]::WriteAllText((Join-Path $deployment 'preflight.json'), (@{ Role = $request.Role } | ConvertTo-Json))
    $taskName = 'FactoryFileRelay-Preflight-' + [guid]::NewGuid().ToString('N')
    $powerShell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -DeploymentDirectory "{1}"' -f
        (Join-Path $PSScriptRoot 'Test-RelaySetup.ps1'), $deployment
    $action = New-ScheduledTaskAction -Execute $powerShell -Argument $arguments
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount
    Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal | Out-Null
    Start-ScheduledTask -TaskName $taskName
    $result = Join-Path $deployment 'preflight.result'
    $deadline = [DateTime]::UtcNow.AddMinutes(2)
    while (-not (Test-Path -LiteralPath $result) -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }
    if (-not (Test-Path -LiteralPath $result)) { exit 17 }
    $preflight = [IO.File]::ReadAllText($result)
    if ($preflight -in '15', '16', '17', '18', '19') { exit ([int]$preflight) }
    if ($preflight -ne '0') { exit 17 }

    $stage = 12
    Start-Service FactoryFileRelay
    Set-Service FactoryFileRelayRclone -StartupType Automatic
    Set-Service FactoryFileRelay -StartupType Automatic
    $completed = $true
    exit 0
} catch {
    exit $stage
} finally {
    if ($taskName) {
        Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    }
    if ($registered -and -not $completed) {
        Set-Service FactoryFileRelay -StartupType Manual -ErrorAction SilentlyContinue
        Set-Service FactoryFileRelayRclone -StartupType Manual -ErrorAction SilentlyContinue
        try { & (Join-Path $PSScriptRoot 'Manage-RelayServices.ps1') -Action Remove } catch { }
    }
    if ($deployment -and -not $completed -and
        -not (Get-Service -Name FactoryFileRelay, FactoryFileRelayRclone -ErrorAction SilentlyContinue)) {
        Remove-Item -LiteralPath (Join-Path $deployment 'rclone.conf') -ErrorAction SilentlyContinue
    }
    if ($locked) { $lock.ReleaseMutex() }
    $lock.Dispose()
}
