# LinFan - Windows packaging

Counterpart to the Linux side (`packaging/install.sh` & co.). Installs the daemon as a
**Windows service (LocalSystem)** and the GUI as a normal Start-menu entry. **Nothing is built** on the
target PC - the build is self-contained (the .NET runtime is included), **no .NET SDK** is required.

## 1. Produce the build (on the Linux/dev machine, cross-publish)

```bash
bash packaging/publish-bin.sh artifacts/LinFan-win-x64/App "" win-x64   # Linux, or Git Bash on Windows
```

Result: `artifacts/LinFan-win-x64/App` (gitignored) with `LinFan.App.exe` and `LinFan.Daemon.exe` sharing one .NET
runtime. Copy the `LinFan-win-x64` folder to the Windows PC.

## 2a. Install - via script (no extra tooling)

In a PowerShell started **as administrator**. The scripts are not signed, and Windows runs no unsigned script by
default - hence `-ExecutionPolicy Bypass`, which applies to this one call only:

```powershell
cd <path>\win                   # the unpacked ZIP; or into the repo: packaging\windows
powershell -ExecutionPolicy Bypass -File .\Install-LinFan.ps1   # source: next to the script (ZIP), in the repo ..\..\artifacts\LinFan-win-x64
powershell -ExecutionPolicy Bypass -File .\Install-LinFan.ps1 -Source C:\path\to\LinFan-win-x64   # explicit source
```

The script stops any running service (upgrade-safe, ramping the fans to hardware auto in the process),
copies to `%ProgramFiles%\LinFan`, registers the service (autostart + failure restart), creates a
Start-menu shortcut, sets up the `LinFan Users` IPC access group, and starts the service - failing if it is not
running within 60 s.
On a first install, **log out and back in once** afterwards - otherwise the GUI cannot connect.

Up to 0.5 the service ran from a separate `Daemon\` folder with its own copy of the runtime; an upgrade points the service
at `App\LinFan.Daemon.exe` and removes that folder once the service runs from there (it stays, with a warning, while a
daemon started by hand still runs from it).

On an upgrade a **running GUI is closed** first (it holds `App\*.dll`, which Windows would not let the
copy overwrite); unsaved editor changes are lost. Only instances started from the install directory are
touched - a GUI running from a source tree keeps going. It is not restarted afterwards, since it would
inherit the elevated rights of the installing shell; start it again from the Start menu.
The old `App\` is moved aside as a whole (retried for up to 10 s while a file is still held) and the new build copied in
its place. If either fails, the previous build stays or is put back and its service is started again; nothing is left
half-replaced.

Remove: `powershell -ExecutionPolicy Bypass -File .\Uninstall-LinFan.ps1` (closes the GUI as well; the config under `%ProgramData%\linfan` is
kept, the group is removed). It refuses while a daemon started by hand from the install folder runs - stop that one
(Ctrl+C in its console) and run the script again.

## 2b. Install - via one-click installer (Inno Setup)

Build from `linfan.iss` on a Windows PC with [Inno Setup 6](https://jrsoftware.org/isdl.php):

```powershell
"C:\Program Files (x86)\Inno Setup 6\ISCC.exe" packaging\windows\linfan.iss
```

Result: `artifacts\LinFan-Setup-0.0.0-dev-win-x64.exe` (`/DAppVersion=X.Y.Z` names a version). The installer
bundles the build, calls the same
PowerShell scripts for the service logic, and ships an uninstaller. The service is registered once the files are in
place; if that step fails, the installer shows a message box that says so and what to run to see the error - the files
stay installed. Setup then ends with exit code 10, which is all a silent install reports besides a line in the setup log
(`/LOG`). Install silently with `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`: a first install adds the user to "LinFan
Users", which needs a new sign-in, and without `/NORESTART` a silent setup restarts Windows for that without asking
(`/VERYSILENT`, and `/SILENT` with `/SUPPRESSMSGBOXES`).

The GUI's **Install update** runs the setup with `/SP- /SILENT /NORESTART /CLOSEAPPLICATIONS /RELAUNCH`
(`UpdateInstaller.SetupArguments`). The GUI starts it unelevated and the setup raises the one UAC prompt itself
(`PrivilegesRequired=admin`). `/SILENT` without `/SUPPRESSMSGBOXES` keeps setup's error boxes - the only report of a
failed update. `/SP-` skips the start-up question, and `/CLOSEAPPLICATIONS` lets the Restart Manager close the running
GUI (`CloseApplications=force`). `/RELAUNCH` activates the `[Run]` entry that starts the GUI again after the installation
(`Check: RelaunchRequested`, `runasoriginaluser`). That entry runs in silent mode too, and only when the switch is given.

Extra over the script path, **"Launch LinFan" on the finish page** - started `runasoriginaluser`, so the GUI runs
unprivileged despite the elevated installer. Shown on **upgrades only**: on a first install the GUI user was just
added to `LinFan Users`, whose membership needs a re-login - the finish page then offers a **restart** instead (a GUI
launched with the pre-add token could not reach the pipe; the install script signals this via a marker file, Inno's
`NeedRestart()` picks it up).

The GUI's start at login is the GUI's own, not the installer's: at a user's first start it writes a per-user
`HKCU\...\CurrentVersion\Run` entry (`LinFan.App.exe --minimized`, hidden in the tray), switched in Settings ›
Program. The installer removes the machine-wide `HKLM` entry that installers up to 0.5 wrote (the unprivileged GUI
could not switch that one off) - so after an upgrade from 0.5 every user's first start turns the start at login on,
also for those who had unticked the old installer option. Uninstalling leaves the user's entry: the elevated uninstaller's HKCU may be the
admin's hive - switch it off in the GUI before uninstalling.

Upgrading **while LinFan runs** needs no manual step: `PrepareToInstall()` stops the service - it retries while
the service is starting or stopping (the service manager restarting a crashed daemon) and goes on only once the service
stays stopped for 5 s, otherwise it aborts after 30 attempts - and the
Restart Manager closes the GUI, which holds `App\*`. The GUI treats that request as a real quit instead
of hiding into the tray - `CloseApplications=force` closes an older GUI that still hides, so the upgrade
never stops at "unable to automatically close all applications". `RestartApplications=no` keeps the
Restart Manager from relaunching the GUI afterwards: it would inherit Setup's elevated token, and the GUI
must stay unprivileged (that is what the finish-page `runasoriginaluser` launch is for). The `/RELAUNCH` entry
above is the separate case: it starts the GUI again, unelevated, only when the setup was started with that switch.

Before it stops the service, setup refuses while a daemon started by hand from the install folder runs (`App\`, or
`Daemon\` up to 0.5): in a silent setup the Restart Manager would close it without asking, killed if it does not end in
time, and it would skip handing the fans back. From just before the first replaced file until the service is registered
again, it is set to manual start, so a boot in between (setup killed, power lost) does not start it from a folder that
holds both versions. If setup ends unfinished - Cancel, or an error answered with Abort - `DeinitializeSetup()` starts
the old service again only when no file was touched yet. Otherwise the service stays stopped, on manual start and
without failure restart (the fans stay on their BIOS control, or at full speed where LinFan could not hand them back),
and a message box asks to run setup again. Silent installs show it too, unless `/SUPPRESSMSGBOXES` is given; a setup log
written with `/LOG` has it either way. A silent caller sees exit code 7 for a refusal (daemon started by hand, service
that would not stop) and 5 for a cancel or abort during the installation.

Setup can also finish with old files among the new ones: a file still in use brings up an error box (**Try again** /
**Skip this file** / **Cancel installation**) in which Skip keeps the old copy, and **Do not close the applications** on
the Preparing page (or `/NOCLOSEAPPLICATIONS`) leads there. Daemon and GUI share `App\` and one .NET runtime, so a
skipped runtime or LinFan DLL would end up under the new daemon. `RegisterService()` therefore first compares every
installed file of `App\` and both scripts with the SHA-256 that ISPP recorded from the payload at compile time (about 2 s
for the full build; the compile stops if the walk did not find `LinFan.Daemon.exe`). A file that cannot be read is read
twice more, a second apart. On a difference it does not run `Install-LinFan.ps1`: the service stays stopped, on manual
start and without failure restart (stopped first if it runs - the held file may be the daemon itself), the message box
and the setup log name the first file that differs (and a daemon started by hand, if one runs by now), neither GUI
launch in `[Run]` starts the GUI from the mixed folder, and setup ends with exit code 10. Close what held the file and
run setup again. A skipped file that did not change between the versions passes. A silent setup with
`/SUPPRESSMSGBOXES` never gets here: it answers the error box with Abort (exit code 5, see above).

The uninstaller refuses the same way while a daemon started by hand from the install folder runs
(`InitializeUninstall()`, the same check as the setup's): it ends with exit code 1 and removes nothing. Under Inno,
`Uninstall-LinFan.ps1` runs only after the uninstall has begun, too late to keep the files of such a daemon. The check
fails closed: while WMI itself fails (`winmgmt` stopped or its repository broken), neither the uninstaller nor the
script uninstalls - repair WMI first.

## Testing calibration without the GUI

The daemon CLI calibrates one fan and prints every step as it is measured. It refuses next to a running daemon, so
stop the service first (administrator PowerShell; fans run on hardware auto meanwhile):

```powershell
Stop-Service LinFan
& "$env:ProgramFiles\LinFan\App\LinFan.Daemon.exe" list                                   # fan ids in [brackets]
& "$env:ProgramFiles\LinFan\App\LinFan.Daemon.exe" calibrate '/lpc/nct6797d/0/control/1'
Start-Service LinFan
```

The result is saved to the config like any calibration. The daemon logs a step that never settled or a speed that does
not rise with the PWM as a warning, also after a GUI calibration (`Calibration ... not settled` /
`check the measurement`).

## Architecture notes

- **Code signing:** the GitHub release workflow (`.github/workflows/windows-release.yml`) signs the executables and
  the installer through SignPath, once the SignPath application is accepted and the workflow is switched on (see the
  code signing policy in the README). Until then the files are **unsigned** - SmartScreen warns on first run, and a
  download is verified against the `SHA256SUMS.txt` published with each release (see `docs/INSTALL.md`).
- **Service = LocalSystem.** Writing PWM via LibreHardwareMonitor/PawnIO needs admin; the slim daemon
  encapsulates the privileged part, the GUI runs unprivileged.
- **IPC = named pipe `\\.\pipe\linfan`.** The DACL grants SYSTEM/administrators full control and the
  local group **`LinFan Users`** read/write - so only intended GUI users can talk to the privileged
  daemon, not every local account. The installer creates the group and adds the GUI user; **group
  membership only takes effect after a re-login** (counterpart to the `linfan` socket group on Linux).
  If the group is missing, the pipe admits only SYSTEM and administrators (fail-closed, like the Linux
  socket): the daemon keeps controlling the fans and logs an error, but the GUI cannot connect. The group
  is resolved **once at service start** - create it before starting the service, or restart the service
  after creating it. The GUI only talks to a pipe owned by SYSTEM, the administrators or its own account,
  so another account cannot pose as the daemon while the service is stopped.
- **Machine-wide config** under `%ProgramData%\linfan\config.json`, so the SYSTEM service and the user
  GUI see the same file (the daemon is the sole writer). No `%AppData%` - that would be per-user and
  invisible to the SYSTEM service. The install script locks the folder down (owner Administrators;
  SYSTEM and administrators full control, users read-only) and removes links planted in it - by default
  every user may create files in a new `%ProgramData%` folder, which the LocalSystem daemon writes to.
  So the daemon's CLI commands that save there (`init`, `calibrate`) need an elevated shell, or
  `LINFAN_CONFIG` pointing elsewhere - and a stopped service: next to a running daemon they refuse (exit code 3).
- **Fail-safe:** on stop (install/upgrade/uninstall, `services.msc`, `net stop`) the daemon ramps the
  fans back to hardware auto (`RestoreDefaults`) via clean service shutdown. The registered failure
  restart brings it back 3 s after a crash, however often it crashes - Windows repeats the last restart
  action for every further failure. A stop with a non-zero exit code counts as a failure too (`failureflag 1`): the
  service that waited next to a daemon started by hand stops with exit code 4 once that one ends, and is started again
  freshly. If the service's control loop hangs for 30 s, its hang watchdog restores the fans, ends the process
  (`TerminateProcess`, exit code 5) and the failure restart brings it back 3 s later (`docs/ARCHITECTURE.md` §7.6).
  An installer that ends unfinished after replacing files removes the failure actions - the service then stays stopped. But: Windows has **no** firmware auto-reversion like `thinkpad_acpi`.
  If the daemon is killed hard (no clean shutdown), the fans may stay at the last PWM set until the
  service runs again - if it does not come back, start it (`Start-Service LinFan`). Closing the console window of a
  daemon started by hand, or of `set`/`calibrate`, is a clean stop: the process waits (up to 4 s) for the hand-back.
- **After a crash, "hardware auto" means 100 % until the next restart.** LibreHardwareMonitor can only hand
  a fan back to the state it found when its process first wrote to it - after a killed daemon, that is the
  dead daemon's manual value. Every process that writes to the fans therefore leaves a marker
  (`%ProgramData%\linfan\lhm-restore.*.marker`) and removes it on a clean exit. If the service may have
  taken over a fan another LinFan process from the same boot had set - a crashed one, or one still running,
  such as an elevated `LinFan.Daemon set`/`calibrate` the service started next to - it returns fans to **100 %**
  instead of hardware auto until the next **restart** (Fast Startup's "Shut down" does not count) and says
  so in its log. Fans with a curve keep following it. Other fan tools (FanControl, HWiNFO, vendor tools) leave no
  marker and can cause the same; and if one of them holds the chip's bus lock, a hand-back to hardware
  auto can still be dropped unnoticed.

## Which version is installed?

- **In the app:** Settings › Program (`LinFan X.Y.Z · <commit>`). If the service runs another version, a second line
  names it.
- **Windows** (one-click installer only - the script install registers no app entry): Settings › Apps ›
  Installed apps (or Control Panel › Programs and Features), entry "LinFan Fan Control".
- **PowerShell** - the installer's entry, then the files themselves, which works for both install ways (the
  product version carries the commit; default install directory):
  ```powershell
  (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\LinFan_is1').DisplayVersion
  (Get-Item "$env:ProgramFiles\LinFan\App\LinFan.App.exe").VersionInfo.ProductVersion
  (Get-Item "$env:ProgramFiles\LinFan\App\LinFan.Daemon.exe").VersionInfo.ProductVersion
  ```
- **The running service** logs its version (`LinFan X.Y.Z+<commit>`) at every start - see the file log below.

## Diagnostics / logs

- **In the app:** Settings › Diagnostics shows the service's log live; *Save diagnosis …* writes one ZIP (logs,
  versions, state, configuration; home folder, user and computer names replaced) for a bug report, and *Locations*
  lists every file path. The app's own error log is `%AppData%\linfan\logs\gui.log`. More in the
  [troubleshooting guide](https://github.com/Patrick-mpy/linfan/blob/main/docs/TROUBLESHOOTING.md).
- **File log** at `%ProgramData%\linfan\logs\linfan.log` - on by default, size-capped (~1 MB, best-effort),
  no config needed. Set the env var `LINFAN_LOG=off` (also `0`/`none`) to disable it, or to an absolute
  path to relocate it. As a LocalSystem service, that env var must be set machine-wide to take effect.
- **Startup discovery dump.** On every service start the daemon logs each detected sensor and, per fan, the
  **effective tachometer**: `(assigned)` = coupled, `(heuristic)` = the hardware's own pairing,
  `(assigned, not detected)` = coupled to a sensor that is not detected, `- no tach` = none (also when its pairing is
  coupled to another fan). This is the first thing to check for a "no tacho signal" report: a fan with `- no tach`
  cannot be calibrated - run the tacho coupling (Settings, or per fan in onboarding)
  or assign one manually.
