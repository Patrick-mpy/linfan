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
; The last file: once it is in place, every installed file is checked against the payload and the service is registered
; and started (RegisterService in [Code]). AfterInstall runs even when this file itself was skipped (measured, Inno 6.7).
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
; installer's elevation, and the GUI must run unprivileged (the service does the privileged work). Neither entry starts
; the GUI from an App\ that still holds old files (FilesMatchPayload): it would run on the mixed runtime and hold the
; files the next setup run has to replace.
Filename: "{app}\App\LinFan.App.exe"; WorkingDir: "{app}\App"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: postinstall nowait skipifsilent runasoriginaluser; Check: FilesMatchPayload
; "Install update" in the GUI runs this setup silently with /RELAUNCH, after the Restart Manager closed the GUI: start
; the new one again. Not postinstall, so it runs in silent mode too; after RegisterService, which has started the service
; unless it reported a failure. runasoriginaluser holds only because the GUI starts setup unelevated and setup raises the
; UAC prompt itself - started elevated, setup would have no unelevated user left and the GUI would run with admin rights.
Filename: "{app}\App\LinFan.App.exe"; WorkingDir: "{app}\App"; Flags: nowait runasoriginaluser; Check: RelaunchRequested and FilesMatchPayload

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
  FilesMixed: Boolean;             // RegisterService found files in {app} that differ from the payload
  ServiceStoppedBySetup: Boolean;  // PrepareToInstall stopped a running service - see DeinitializeSetup
  InstallStarted: Boolean;         // ssInstall reached: from here on files may be replaced
  ServiceStarted: Boolean;         // RegisterService ran the script - see DeinitializeSetup
  InstallCompleted: Boolean;       // past the point where Inno could still roll back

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

// Stops the service until it stays stopped; absent or already stopped needs no stop (StopIssued tells). 'net stop'
// waits until the stop is done (fans -> auto), but refuses a service in START_PENDING or STOP_PENDING (the SCM
// restarting a crashed daemon, a stop still running), so it is tried again, up to 30 attempts - each waits for 'net
// stop' and the stable-stop check, well over 30 s in all. False: the service is still not stopped.
function StopService(var StopIssued: Boolean): Boolean;
var
  rc: Integer;
  attempt: Integer;
begin
  Result := True;
  StopIssued := False;
  for attempt := 1 to 30 do
  begin
    if ServiceStaysStopped() then
      Exit;
    StopIssued := True;
    Exec(ExpandConstant('{sys}\net.exe'), 'stop LinFan /y', '', SW_HIDE, ewWaitUntilTerminated, rc);
    Sleep(1000);
  end;
  Result := False;
end;

// First install: the service script just added the GUI user to "LinFan Users", and Windows only
// applies group membership at sign-in - until then the pipe stays unreachable for the GUI. The
// script signals that via the marker file; offering Inno's restart prompt here also suppresses the
// "Launch LinFan" postinstall checkbox (it could not connect with the pre-add token anyway).
// Upgrades (user already a member -> no marker) keep the launch checkbox and skip the prompt.
// A silent setup shows no page and, with /NORESTART, no prompt either - on purpose no extra message box: winget passes
// /SUPPRESSMSGBOXES, so it would never show there, and an update run from the GUI rarely adds anyone. Whoever meets
// the refused pipe gets the GUI's own hint to log out and back in.
function NeedRestart(): Boolean;
begin
  Result := FileExists(ExpandConstant('{tmp}\relogin-required.flag'));
end;

// A daemon started by hand from this installation (run, set, calibrate - up to 0.5 from Daemon\, now from App\)
// survives the service stop, and the Restart Manager would then close it for holding App\ - in a silent setup without
// asking, and killed if it does not end in time, which skips its restore and leaves the fans on its last manual PWM.
// Mirrors Get-HandStartedDaemon in Install-LinFan.ps1 and Uninstall-LinFan.ps1 - change all three together: the
// service's own process is left out by its PID, and a daemon whose path WMI cannot read counts as one from here (it
// may be). Returns its PID, 0 for none; ExePath stays empty for an unreadable path. Raises when WMI fails, so no caller
// reads that as "none".
function FindHandStartedDaemon(var ExePath: String): Integer;
var
  locator, wmi, found, item, path: Variant;
  servicePid, pid, i: Integer;
  appDir, exe: String;
begin
  Result := 0;
  ExePath := '';
  appDir := ExpandConstant('{app}');
  locator := CreateOleObject('WbemScripting.SWbemLocator');
  wmi := locator.ConnectServer('.', 'root\CIMV2');
  servicePid := 0;
  found := wmi.ExecQuery('SELECT ProcessId FROM Win32_Service WHERE Name=''LinFan''');
  if found.Count > 0 then
  begin
    item := found.ItemIndex(0);
    servicePid := item.ProcessId;
  end;
  found := wmi.ExecQuery('SELECT ProcessId, ExecutablePath FROM Win32_Process WHERE Name=''LinFan.Daemon.exe''');
  for i := 0 to found.Count - 1 do
  begin
    item := found.ItemIndex(i);
    pid := item.ProcessId;
    path := item.ExecutablePath;
    if pid <> servicePid then
    begin
      if VarIsNull(path) or VarIsEmpty(path) then
      begin
        Result := pid;
        Exit;
      end;
      exe := path;
      // A prefix compare, case-insensitive like the file system.
      if (CompareText(Copy(exe, 1, Length(appDir) + 5), appDir + '\App\') = 0)
        or (CompareText(Copy(exe, 1, Length(appDir) + 8), appDir + '\Daemon\') = 0) then
      begin
        Result := pid;
        ExePath := exe;
        Exit;
      end;
    end;
  end;
end;

// Why setup or uninstall must not go on, '' when no daemon started by hand runs from here. Again names the retry
// ("start the setup again"); NothingChanged: no file was touched yet. A WMI failure refuses too.
function HandStartedDaemonRefusal(const Again: String; NothingChanged: Boolean): String;
var
  daemonPid: Integer;
  daemonPath: String;
begin
  Result := '';
  try
    daemonPid := FindHandStartedDaemon(daemonPath);
  except
    Result := 'Could not check for a LinFan daemon started by hand (' + GetExceptionMessage + '). ';
    if NothingChanged then
      Result := Result + 'Nothing was changed; ' + Again + '.';
    Exit;
  end;
  if daemonPid = 0 then
    Exit;
  if daemonPath = '' then
    Result := 'A LinFan daemon is running whose path could not be read (PID ' + IntToStr(daemonPid) + ') - it may '
      + 'run from ' + ExpandConstant('{app}') + '. Stop it and ' + Again + '.'
  else
    Result := 'A LinFan daemon started by hand from ' + ExpandConstant('{app}') + ' is still running (PID '
      + IntToStr(daemonPid) + '). Stop it (Ctrl+C in its console) and ' + Again + '.';
end;

// '' when {app}\RelPath holds exactly the file this setup carries, else why not. A file still locked makes the hash
// raise: read again twice, a second apart, since a scanner may hold a file it just saw written; then any error counts as
// a mismatch. Different content is final at once.
function FileDiffers(const RelPath, Sha256: String): String;
var
  attempt: Integer;
begin
  for attempt := 1 to 3 do
  begin
    Result := '';
    try
      if CompareText(GetSHA256OfFile(ExpandConstant('{app}\') + RelPath), Sha256) <> 0 then
        Result := RelPath + ' is not the file this setup installs';
      Exit;
    except
      Result := RelPath + ' could not be read (' + GetExceptionMessage + ')';
    end;
    if attempt < 3 then
      Sleep(1000);
  end;
end;

// Every file [Files] installs, with its SHA-256, taken from the payload at compile time. ISPP walks App\ and its
// subfolders breadth-first and, like Inno's wildcard, leaves out hidden files and folders (measured with Inno 6.7); a
// #define inside a #sub would be local, hence the #expr assignments. A walk that finds nothing would compile and check
// nothing (another Inno build, Wine in CI), so the build stops unless it emitted the daemon.
#define PayloadApp AddBackslash(SourcePath) + PayloadDir + "\App"
#define ManifestQueue "|"
#define ManifestDir ""
#define ManifestFind 0
#define ManifestFound 0
#define ManifestName ""
#define ManifestHasDaemon 0
#sub EmitManifestEntry
  #expr ManifestName = FindGetFileName(ManifestFind)
  #if ManifestName != "." && ManifestName != ".."
    #if DirExists(PayloadApp + ManifestDir + "\" + ManifestName)
      #expr ManifestQueue = ManifestQueue + ManifestDir + "\" + ManifestName + "|"
    #else
      #if Pos("'", ManifestName) > 0
        #error A payload file name with an apostrophe would break the [Code] string literal
      #endif
      #if ManifestDir == "" && LowerCase(ManifestName) == "linfan.daemon.exe"
        #expr ManifestHasDaemon = 1
      #endif
  if Result = '' then Result := FileDiffers('App{#ManifestDir}\{#ManifestName}', '{#GetSHA256OfFile(PayloadApp + ManifestDir + "\" + ManifestName)}');
    #endif
  #endif
#endsub
#sub EmitManifestDir
  #expr ManifestDir = Copy(ManifestQueue, 1, Pos("|", ManifestQueue) - 1)
  #expr ManifestQueue = Copy(ManifestQueue, Pos("|", ManifestQueue) + 1)
  #for {ManifestFind = ManifestFound = FindFirst(PayloadApp + ManifestDir + "\*", faDirectory | faSysFile); ManifestFound; ManifestFound = FindNext(ManifestFind)} EmitManifestEntry
  #if ManifestFind
    #expr FindClose(ManifestFind)
  #endif
#endsub

// The first installed file that differs from the payload, '' when all match. A file in use can be skipped - the copy
// error offers "Skip this file", the Preparing page "Do not close the applications" (/NOCLOSEAPPLICATIONS) - and setup
// then finishes with old files among the new ones. Daemon and GUI share App\ and its .NET runtime, so the daemon would
// run on a mix of both versions. Compared by content: a skipped file that did not change between the versions passes.
function FirstMismatchedFile(): String;
begin
  Result := '';
#for {0; ManifestQueue != ""; 0} EmitManifestDir
#if !ManifestHasDaemon
  #error The payload walk did not find App\LinFan.Daemon.exe - the installed-file check would be empty
#endif
  if Result = '' then Result := FileDiffers('Install-LinFan.ps1', '{#GetSHA256OfFile(AddBackslash(SourcePath) + "Install-LinFan.ps1")}');
  if Result = '' then Result := FileDiffers('Uninstall-LinFan.ps1', '{#GetSHA256OfFile(AddBackslash(SourcePath) + "Uninstall-LinFan.ps1")}');
end;

// Keeps the service from starting at boot or on failure, then stops it while it can still hand the fans back. False: it
// is still not stopped, or still set to start with Windows. A failure restart left in place only acts once someone
// starts the stopped service by hand, so that one is logged, not reported. Install-LinFan.ps1 sets start type and failure
// actions again on its next successful run.
function KeepServiceStopped(): Boolean;
var
  rc: Integer;
  manual, stopIssued: Boolean;
begin
  if not Exec(ExpandConstant('{sys}\sc.exe'), 'failure LinFan reset= 0 actions= ""', '', SW_HIDE,
    ewWaitUntilTerminated, rc) or (rc <> 0) then
    Log('Clearing the LinFan service''s failure restart failed (code ' + IntToStr(rc) + ').');
  manual := Exec(ExpandConstant('{sys}\sc.exe'), 'config LinFan start= demand', '', SW_HIDE, ewWaitUntilTerminated, rc)
    and (rc = 0);
  if not manual then
    Log('Setting the LinFan service to manual start failed (code ' + IntToStr(rc) + ').');
  Result := StopService(stopIssued) and manual;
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
  daemon: String;
begin
  WizardForm.CancelButton.Enabled := False;
  WizardForm.StatusLabel.Caption := 'Checking the installed files …';
  // Not started from a mix of old and new files. The in-use file that kept an old version may be the daemon itself
  // (the SCM restarted it after the stop), so the service is stopped for good here, not only left alone - or a daemon
  // started by hand after PrepareToInstall checked, which is named, not stopped.
  detail := FirstMismatchedFile();
  if detail <> '' then
  begin
    ServiceSetupFailed := True;
    FilesMixed := True;
    Log('Not starting the LinFan service: ' + detail + '.');
    if ServiceExists() and not KeepServiceStopped() then
      state := 'The LinFan service could not be stopped or set to manual start, so it may run from this partly updated '
        + 'installation. Stop it in services.msc (or "net stop LinFan" as administrator). '
    else
      state := 'The LinFan service is not running and does not start with Windows. ';
    daemon := HandStartedDaemonRefusal('run this setup again', False);
    if daemon <> '' then
    begin
      Log(daemon);
      state := state + #13#10#13#10 + daemon;
    end
    else if not ServiceActive() then
      state := state + 'The fans are under their BIOS control, or at full speed where LinFan could not hand them back '
        + 'safely.';
    SuppressibleMsgBox('Setup could not replace all LinFan files: ' + detail + '. A program was probably still using '
      + 'it.' + #13#10#13#10 + 'So that LinFan does not run from a mix of old and new files, its service was not '
      + 'started. ' + state + #13#10#13#10 + 'Close all LinFan windows and run this setup again.',
      mbCriticalError, MB_OK, IDOK);
    Exit;
  end;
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
  // The service is stopped before copying, so it runs only if the script started it before failing - or the SCM is
  // restarting a daemon that crashed at its start. Its start type is automatic again only if the script got as far as
  // changing the service (CurStepChanged set it to manual); then the next boot tries again.
  if ServiceActive() then
    state := 'The LinFan service is running or starting, but its setup did not finish - it may keep restarting. '
  else
    state := 'The LinFan service is not running: the fans are under their BIOS control, or at full speed where '
      + 'LinFan could not hand them back safely. ';
  SuppressibleMsgBox('The LinFan files were installed, but setting up the LinFan service failed (' + detail + ').'
    + #13#10#13#10 + state
    + 'Depending on how far its setup got, the service starts again with Windows or stays off until this setup has '
    + 'run successfully.' + #13#10#13#10
    + 'To see the error, run this in a PowerShell started as administrator:' + #13#10#13#10
    + ExpandConstant('powershell -ExecutionPolicy Bypass -File "{app}\Install-LinFan.ps1" -InstallDir "{app}" '
      + '-InstallerManaged') + #13#10#13#10
    + 'or run this setup again.', mbCriticalError, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  rc: Integer;
begin
  if CurStep = ssInstall then
  begin
    InstallStarted := True;
    // From here until RegisterService, App\ may hold files of both versions (a rollback deletes only files that were
    // new, it restores none), and a daemon crashing on a missing or mismatched file would leave the fans on its last
    // PWM. A boot in that window - setup killed, power lost - must not start it: Install-LinFan.ps1 sets automatic
    // start again once the service points to the new files.
    if ServiceExists() then
    begin
      Log('Setting the LinFan service to manual start while its files are replaced.');
      Exec(ExpandConstant('{sys}\sc.exe'), 'config LinFan start= demand', '', SW_HIDE, ewWaitUntilTerminated, rc);
    end;
  end
  else if CurStep = ssPostInstall then
    InstallCompleted := True;
end;

// Setup ends without finishing: a cancel (the silent progress window has a Cancel button too), a copy error answered
// with Abort, a rollback after RegisterService, or PrepareToInstall refusing. Nothing else would tell the user - a
// silent setup ends without a page - so this does, in a box /SUPPRESSMSGBOXES drops (a /LOG log keeps it).
//  - Nothing installed yet (ssInstall not reached): the service's files are the ones it ran from - if setup stopped
//    it, start it again.
//  - Otherwise App\ may be mixed (see CurStepChanged), whoever stopped the service. Keep it from starting at boot or
//    on failure first, then stop it cleanly, while it can still hand the fans back; setup run again re-registers it.
procedure DeinitializeSetup();
var
  rc: Integer;
begin
  if InstallCompleted then
    Exit;
  if not InstallStarted then
  begin
    if not ServiceStoppedBySetup then
      Exit;
    Log('Setup ended before installing any file - starting the LinFan service again.');
    Exec(ExpandConstant('{sys}\net.exe'), 'start LinFan', '', SW_HIDE, ewWaitUntilTerminated, rc);
    if ServiceActive() then
      Exit;
    Log('The LinFan service did not start again.');
    SuppressibleMsgBox('Setup did not finish and changed no files, but the LinFan service it had stopped did not start '
      + 'again. The fans are under their BIOS control, or at full speed where LinFan could not hand them back safely.'
      + #13#10#13#10 + 'Start the service in services.msc (or "net start LinFan" as administrator), '
      + 'or run this setup again.', mbError, MB_OK, IDOK);
    Exit;
  end;
  if not ServiceExists() then
    Exit;
  Log('Setup ended after it may have replaced files - setting the LinFan service to manual start and stopping it.');
  if not KeepServiceStopped() then
  begin
    Log('The LinFan service could not be stopped or set to manual start.');
    SuppressibleMsgBox('Setup did not finish, and the LinFan service could not be stopped or set to manual start. It '
      + 'may run from a LinFan installation that is now partly updated.' + #13#10#13#10
      + 'Stop it in services.msc (or "net stop LinFan" as administrator), then run this setup again.',
      mbCriticalError, MB_OK, IDOK);
    Exit;
  end;
  SuppressibleMsgBox('Setup did not finish. LinFan may now be only partly installed, so its service stays stopped '
    + 'and does not start with Windows either.' + #13#10#13#10
    + 'The fans are under their BIOS control, or at full speed where LinFan could not hand them back safely.'
    + #13#10#13#10 + 'Run this setup again to finish the installation and start fan control.', mbError, MB_OK, IDOK);
end;

// Check of both GUI launches in [Run].
function FilesMatchPayload(): Boolean;
begin
  Result := not FilesMixed;
end;

// The GUI's "Install update" passes /RELAUNCH (UpdateInstaller.SetupArguments); Inno ignores switches it does not know.
function RelaunchRequested(): Boolean;
var
  i: Integer;
begin
  Result := False;
  for i := 1 to ParamCount do
    if CompareText(ParamStr(i), '/RELAUNCH') = 0 then
    begin
      Result := True;
      Exit;
    end;
end;

// Asked only when setup would otherwise end with 0.
function GetCustomSetupExitCode(): Integer;
begin
  if ServiceSetupFailed then
    Result := ServiceSetupFailedExitCode
  else
    Result := 0;
end;

// The uninstaller would delete the files of a daemon started by hand underneath it - the DLLs it has not loaded yet,
// with its restore still ahead. Uninstall-LinFan.ps1 checks only in manual mode: under Inno it runs after the uninstall
// has begun, too late to keep the files. So refuse here, before anything changes: the uninstaller ends with exit code 1
// and removes nothing. The box (dropped by /SUPPRESSMSGBOXES) also puts the reason into a /LOG log. App\ and Daemon\ are
// the only places a daemon runs from, so the narrower prefix than the script's whole folder misses none.
function InitializeUninstall(): Boolean;
var
  reason: String;
begin
  reason := HandStartedDaemonRefusal('run the uninstall again', True);
  Result := reason = '';
  if not Result then
    SuppressibleMsgBox(reason, mbCriticalError, MB_OK, IDOK);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  stopped, stopIssued: Boolean;
begin
  // Checked before the service stops, so a refusal changes nothing.
  Result := HandStartedDaemonRefusal('start the setup again', True);
  if Result <> '' then
    Exit;
  // Before copying: stop a running service, otherwise LinFan.Daemon.exe is in use and the upgrade aborts with a sharing
  // error. If it does not stay stopped (it hangs, or crashes and restarts every time), the fan-controlling daemon may
  // still run: ABORT setup instead of overwriting an in-use EXE. The flag is only ever raised: after Back, a second
  // call finds the service already stopped.
  stopped := StopService(stopIssued);
  if stopIssued then
    ServiceStoppedBySetup := True;
  if not stopped then
    Result := 'The running LinFan service could not be stopped. Please stop it manually '
      + '(services.msc or "net stop LinFan") and start the setup again.';
end;
