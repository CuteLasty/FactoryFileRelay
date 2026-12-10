#ifndef Payload
  #error Payload is required
#endif
#ifndef ReleaseVersion
  #error ReleaseVersion is required
#endif

[Setup]
AppId=FactoryFileRelay
AppName=FactoryFileRelay
AppVersion={#ReleaseVersion}
DefaultDirName={autopf}\FactoryFileRelay
DefaultGroupName=FactoryFileRelay
UsePreviousGroup=no
DisableDirPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=no
OutputBaseFilename=FactoryFileRelay-{#ReleaseVersion}-win-x64-Setup

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\FactoryFileRelay Configuration"; Filename: "{app}\setup\FactoryFileRelay.Setup.exe"

[Run]
Filename: "{app}\setup\FactoryFileRelay.Setup.exe"; Description: "Open FactoryFileRelay Configuration"; Flags: postinstall skipifsilent runasoriginaluser unchecked

[UninstallDelete]
Type: files; Name: "{app}\rclone\FactoryFileRelayRclone.xml"

[Code]
function Lifecycle(Action: String): Boolean;
var
  ExitCode: Integer;
  Script: String;
begin
  Script := ExpandConstant('{app}\Manage-RelayServices.ps1');
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + Script + '" -Action ' + Action,
    '', SW_HIDE, ewWaitUntilTerminated, ExitCode) and (ExitCode = 0);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if FileExists(ExpandConstant('{app}\Manage-RelayServices.ps1')) then
    if not Lifecycle('Stop') then
      Result := 'Unable to stop the managed services. Check service ownership and status.';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    if not Lifecycle('Remove') then
      RaiseException('Unable to remove the managed services. Check service ownership and status.');
end;
