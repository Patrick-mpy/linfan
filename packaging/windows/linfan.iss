; Inno Setup script for LinFan (Windows) - produces a one-click installer from the
; cross-published, self-contained win-x64 build.
;
; COMPILE on Windows with Inno Setup 6 (https://jrsoftware.org/isdl.php):
;   "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" packaging\windows\linfan.iss
; Produce the build first (bash: Linux, or Git Bash on Windows) - Daemon and App in one folder, one shared runtime:
;   bash packaging/publish-bin.sh artifacts/LinFan-win-x64/App "" win-x64
;
; The service registration is handled by the PowerShell scripts (single source of truth for the
; service logic); Inno only places the files, calls the scripts and manages the shortcuts. The GUI's
; start at login is the GUI's own (Settings > Program, a per-user HKCU entry it turns on at its first start).

#define AppName "LinFan"
; Fallback for manual builds (marked as not a release); the release pipeline injects the version from the git tag
; via ISCC /DAppVersion=X.Y.Z (single source of truth = git tag).
#ifndef AppVersion
  #define AppVersion "0.0.0-dev"
#endif
#define AppPublisher "LinFan"
; Source of the published artifacts, relative to this script (packaging\windows\ -> repo root\artifacts).
#define PayloadDir "..\..\artifacts\LinFan-win-x64"

[Setup]
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Brand the installer itself and its "Apps & features" entry - otherwise both show the stock Inno icon.
SetupIconFile=..\..\src\LinFan.App\Assets\linfan.ico
UninstallDisplayIcon={app}\App\LinFan.App.exe
OutputDir=..\..\artifacts
OutputBaseFilename=LinFan-Setup-{#AppVersion}-win-x64
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
; Writing PWM + registering the service need elevated rights.
PrivilegesRequired=admin
; A second setup started while one runs (a double-click, or one per signed-in user) would race the first over the
; service stop, App\ and the service registration - it says "Setup is already running" and exits instead.
SetupMutex=LinFanSetupMutex,Global\LinFanSetupMutex
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName={#AppName} Fan Control
; The service scripts run hidden, so their console hints never reach the user - the re-login needed
; for the "LinFan Users" group membership is shown on this page instead.
InfoAfterFile=PostInstall.txt
; A running GUI holds App\*, so the Restart Manager has to close it before the files are replaced. Since
; 0.3.2 it closes on that request; "force" covers the upgrade FROM an older GUI, which only hid itself
; into the tray and left setup asking the user to close it by hand.
CloseApplications=force
; Never let the Restart Manager restart what it closed: it would relaunch the GUI with SETUP's elevated
; token. The GUI must stay unprivileged - hence the runasoriginaluser launch on the finish page.
RestartApplications=no

[InstallDelete]
; Inno never removes a file a newer build stopped shipping. These two pile up in App\: debug symbols from builds that
; carried them, and the .NET debugger DLL whose name holds the runtime version (one more with every runtime update).
; Neither is needed to run, so deleting them is harmless even if setup is cancelled afterwards; the current DLL is
; installed again by [Files].
Type: files; Name: "{app}\App\*.pdb"
Type: files; Name: "{app}\App\mscordaccore_*.dll"

[Files]
; Daemon and GUI share App\ and one .NET runtime. Up to 0.5 the daemon had its own Daemon\ folder; Install-LinFan.ps1
; removes it once the service runs from App\, so a cancelled setup leaves the old service runnable.
Source: "{#PayloadDir}\App\*"; DestDir: "{app}\App"; Flags: recursesubdirs createallsubdirs ignoreversion
Source: "Install-LinFan.ps1";   DestDir: "{app}"; Flags: ignoreversion
; The last file: once it is in place, the service is registered and started (RegisterService in [Code]).
Source: "Uninstall-LinFan.ps1"; DestDir: "{app}"; Flags: ignoreversion; AfterInstall: RegisterService

[Icons]
; GUI as a normal user; the uninstaller removes this shortcut again automatically.
Name: "{group}\LinFan"; Filename: "{app}\App\LinFan.App.exe"; WorkingDir: "{app}\App"; Comment: "Fan curves, temperatures & speeds"
Name: "{group}\Uninstall LinFan"; Filename: "{uninstallexe}"

[Registry]
; Installers up to 0.5 wrote a machine-wide autostart (HKLM Run), which the unprivileged GUI cannot switch off.
; Removed on install (ValueType none + deletevalue only deletes); the GUI keeps a per-user entry instead. The installer
; cannot remove that one on uninstall: elevated, its HKCU may be the admin's hive, not the user's.
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#AppName}"; Flags: deletevalue uninsdeletevalue

[Run]
; The service itself is registered and started from [Files] (AfterInstall: RegisterService), not here: a [Run] entry's
; exit code is ignored, and it runs after NeedRestart() has been asked.
; Finish page "Launch LinFan": runasoriginaluser is essential - without it the GUI would inherit the
; installer's elevation, and the GUI must run unprivileged (the service does the privileged work).
Filename: "{app}\App\LinFan.App.exe"; WorkingDir: "{app}\App"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallRun]
; Remove the service cleanly (stop -> fans to hardware auto) before Inno deletes the files.
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\Uninstall-LinFan.ps1"" -InstallDir ""{app}"" -InstallerManaged"; RunOnceId: "RemoveLinFanService"; Flags: runhidden waituntilterminated

[Code]
const
  SWP_NOSIZE = $0001;
  SWP_NOMOVE = $0002;
  HWND_TOPMOST = -1;
  HWND_NOTOPMOST = -2;

function SetWindowPos(hWnd: HWND; hWndInsertAfter: HWND; X, Y, cx, cy: Integer; uFlags: UINT): BOOL;
  external 'SetWindowPos@user32.dll stdcall';
function SetForegroundWindow(hWnd: HWND): BOOL;
  external 'SetForegroundWindow@user32.dll stdcall';
function SetTimer(hWnd: HWND; nIDEvent, uElapse: LongWord; lpTimerFunc: LongWord): LongWord;
  external 'SetTimer@user32.dll stdcall';
function KillTimer(hWnd: HWND; uIDEvent: LongWord): BOOL;
  external 'KillTimer@user32.dll stdcall';

const
  // Setup's exit code when the files went in but the service setup failed - past Inno's own codes 1-8.
  ServiceSetupFailedExitCode = 10;

var
  FrontTimer: LongWord;
  ServiceSetupFailed: Boolean;
  ServiceStarted: Boolean;    // RegisterService ran the script - see DeinitializeSetup
  InstallCompleted: Boolean;  // past the point where Inno could still roll back

// Started from a browser or Explorer, setup relaunches itself elevated after the UAC prompt, and Windows' foreground
// lock keeps that new process's wizard behind the window the user came from. Making it topmost for a moment is not
// subject to that lock and raises it; dropping topmost again leaves it an ordinary window. A timer, because the first
// page event comes before the wizard is on screen, where all of this would be lost; it acts once the wizard shows.
procedure BringWizardToFront(Wnd: HWND; Msg: UINT; IdEvent: UINT_PTR; Time: DWORD);
begin
  if not WizardForm.Visible then
    Exit;
  KillTimer(0, FrontTimer);
  SetWindowPos(WizardForm.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE or SWP_NOSIZE);
  SetWindowPos(WizardForm.Handle, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE or SWP_NOSIZE);
  SetForegroundWindow(WizardForm.Handle);
end;

procedure InitializeWizard();
begin
  if not WizardSilent then
    FrontTimer := SetTimer(0, 0, 200, CreateCallback(@BringWizardToFront));
end;

// Does the service exist in any state but STOPPED? Via exit codes, so it works without capturing stdout: 'find
// "STATE"' fails for an absent service, 'find "STOPPED"' succeeds for a stopped one. Starting, stopping and running all
// count - a service caught in START_PENDING or STOP_PENDING must be stopped before its files are replaced too.
function ServiceActive(): Boolean;
var
  rc: Integer;
begin
  Result := Exec(ExpandConstant('{cmd}'),
    '/c sc query LinFan | find "STATE" >nul 2>&1 && (sc query LinFan | find "STOPPED" >nul 2>&1 && exit 1 || exit 0)',
    '', SW_HIDE, ewWaitUntilTerminated, rc) and (rc = 0);
end;

// First install: the service script just added the GUI user to "LinFan Users", and Windows only
// applies group membership at sign-in - until then the pipe stays unreachable for the GUI. The
// script signals that via the marker file; offering Inno's restart prompt here also suppresses the
// "Launch LinFan" postinstall checkbox (it could not connect with the pre-add token anyway).
// Upgrades (user already a member -> no marker) keep the launch checkbox and skip the prompt.
function NeedRestart(): Boolean;
begin
  Result := FileExists(ExpandConstant('{tmp}\relogin-required.flag'));
end;

// Register + start the service (files are already in {app} -> -InstallerManaged). Called as the AfterInstall of the
// last [Files] entry: Inno asks NeedRestart() once after [Icons] and [Registry] - before [Run] and ssPostInstall - and
// the script's relogin marker has to exist by then. Cancel is switched off first: a rollback now would delete files the
// newly started service runs from. For the same reason no [Files], [INI] or writing [Registry] entry may run after it;
// a failure Inno answers with Abort anyway (saving the uninstall log) is caught in DeinitializeSetup. PowerShell by its full path, no PATH lookup; in 64-bit install mode Exec starts the
// 64-bit one, which the script's local-group cmdlets need. A failure is reported with what it leaves behind instead of ending in "Setup has
// finished": a message box, a line in the setup log and setup's exit code (the only signal of a silent install).
procedure RegisterService();
var
  rc: Integer;
  detail: String;
  state: String;
begin
  WizardForm.CancelButton.Enabled := False;
  WizardForm.StatusLabel.Caption := 'Registering and starting the LinFan service …';
  ServiceStarted := True;
  if Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    ExpandConstant('-NoProfile -ExecutionPolicy Bypass -File "{app}\Install-LinFan.ps1" -InstallDir "{app}" '
      + '-InstallerManaged -ReloginMarker "{tmp}\relogin-required.flag"'),
    '', SW_HIDE, ewWaitUntilTerminated, rc) then
  begin
    if rc = 0 then
      Exit;
    detail := 'exit code ' + IntToStr(rc);
  end
  else
    detail := 'PowerShell did not start: ' + SysErrorMessage(rc);
  ServiceSetupFailed := True;
  Log('Setting up the LinFan service failed (' + detail + ').');
  // Setup stopped the service before copying, so it runs only if the script started it before failing - or the SCM is
  // restarting a daemon that crashed at its start. Its start type stays automatic: the next boot tries again, with the
  // old program path if the script failed before changing it.
  if ServiceActive() then
    state := 'The LinFan service is running or starting, but its setup did not finish - it may keep restarting. '
  else
    state := 'The LinFan service is not running: the fans are under their BIOS control, or at full speed where '
      + 'LinFan could not hand them back safely. ';
  SuppressibleMsgBox('The LinFan files were installed, but setting up the LinFan service failed (' + detail + ').'
    + #13#10#13#10 + state
    + 'At the next start of Windows the service may start again, possibly in its previous version.' + #13#10#13#10
    + 'To see the error, run this in a PowerShell started as administrator:' + #13#10#13#10
    + ExpandConstant('powershell -ExecutionPolicy Bypass -File "{app}\Install-LinFan.ps1" -InstallDir "{app}" '
      + '-InstallerManaged') + #13#10#13#10
    + 'or run this setup again.', mbCriticalError, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    InstallCompleted := True;
end;

// Setup ends. If it rolled back after RegisterService started the service, the files the service runs from are gone
// except the ones it holds open, and a crash on loading a missing one would leave the fans on their last PWM. Stop it
// cleanly now, while it can still hand the fans back, and keep it from starting at boot or on failure.
procedure DeinitializeSetup();
var
  rc: Integer;
begin
  if not ServiceStarted or InstallCompleted then
    Exit;
  Log('Setup rolled back after starting the LinFan service - stopping it and setting it to manual start.');
  Exec(ExpandConstant('{sys}\net.exe'), 'stop LinFan /y', '', SW_HIDE, ewWaitUntilTerminated, rc);
  Exec(ExpandConstant('{sys}\sc.exe'), 'config LinFan start= demand', '', SW_HIDE, ewWaitUntilTerminated, rc);
  Exec(ExpandConstant('{sys}\sc.exe'), 'failure LinFan reset= 0 actions= ""', '', SW_HIDE, ewWaitUntilTerminated, rc);
end;

// Asked only when setup would otherwise end with 0.
function GetCustomSetupExitCode(): Integer;
begin
  if ServiceSetupFailed then
    Result := ServiceSetupFailedExitCode
  else
    Result := 0;
end;

// Is the service installed at all? 'sc query' fails for an absent one.
function ServiceExists(): Boolean;
var
  rc: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\sc.exe'), 'query LinFan', '', SW_HIDE, ewWaitUntilTerminated, rc) and (rc = 0);
end;

// Stopped, and still stopped a while later: a crashed daemon reads STOPPED in the pause before the SCM restarts it (its
// failure action restarts after 3 s, Install-LinFan.ps1), and copying then would race that restart.
function ServiceStaysStopped(): Boolean;
begin
  Result := False;
  if ServiceActive() then
    Exit;
  if not ServiceExists() then
  begin
    Result := True;
    Exit;
  end;
  Sleep(5000);
  Result := not ServiceActive();
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  rc: Integer;
  attempt: Integer;
begin
  Result := '';
  // Before copying: stop a running service, otherwise LinFan.Daemon.exe is in use and the upgrade
  // aborts with a sharing error. 'net stop' waits until the stop is done (fans -> auto).
  // Absent/already stopped -> no stop needed. 'net stop' refuses a service in START_PENDING or STOP_PENDING (the SCM
  // restarting a crashed daemon, a stop still running), so it is tried again, up to 30 attempts (each waits for 'net
  // stop' and the stable-stop check - well over 30 s in all). If the service is still not stopped then (it hangs, or
  // crashes and restarts every time), the fan-controlling daemon may still run: ABORT setup instead of overwriting an
  // in-use EXE.
  for attempt := 1 to 30 do
  begin
    if ServiceStaysStopped() then
      Exit;
    Exec(ExpandConstant('{sys}\net.exe'), 'stop LinFan /y', '', SW_HIDE, ewWaitUntilTerminated, rc);
    Sleep(1000);
  end;
  Result := 'The running LinFan service could not be stopped. Please stop it manually '
    + '(services.msc or "net stop LinFan") and start the setup again.';
end;
