# LinFan - Installation & Operation

Install, build, run locally, and install as a service - Linux, Windows, and macOS. Overview and architecture:
[README.md](../README.md) · [docs/ARCHITECTURE.md](ARCHITECTURE.md). Something not working:
[TROUBLESHOOTING.md](TROUBLESHOOTING.md).

## Install a release

Download the file for your system from the [releases page](https://github.com/Patrick-mpy/linfan/releases) - nothing
needs to be built. Once the first package-manager submissions are accepted, winget and the AUR offer the same release
(rows marked *once published* below).

| System | Install | Remove |
|---|---|---|
| Debian, Ubuntu | `sudo apt install ./linfan_<version>_amd64.deb` | `sudo apt remove linfan` (settings stay) or `sudo apt purge linfan` (also deletes `/etc/linfan`, the `linfan` group and the sensor driver entry) |
| Other Linux | the `.run` file or the tarball, see the [README](../README.md#install-a-release) | `sudo /opt/linfan/uninstall.sh` (settings stay in `/etc/linfan`) |
| Windows | [PawnIO](https://pawnio.eu) first, then `LinFan-Setup-<version>-win-x64.exe` | Settings › Apps › Installed apps › *LinFan Fan Control* |
| Windows, winget (*once published*) | `winget install LinFan.LinFan` - PawnIO is a declared dependency; install it first if winget does not pull it in | Settings › Apps › Installed apps › *LinFan Fan Control* |
| Windows, ZIP | `powershell -ExecutionPolicy Bypass -File .\win\Install-LinFan.ps1` in an admin PowerShell | `powershell -ExecutionPolicy Bypass -File .\win\Uninstall-LinFan.ps1` |
| Arch Linux, AUR (*once published*) | `yay -S linfan-bin` (or any AUR helper), then `sudo systemctl enable --now linfan-daemon` and `sudo usermod -aG linfan $USER` - the package does not enable the service itself | `sudo pacman -R linfan-bin` (stops and disables the service first) |

After the first install, **log out and back in once** - only then may your account talk to the service. The rest of
this page is about building LinFan yourself and the details of the service.

## Building from source: prerequisites

- **.NET 10 SDK** to build (the target framework is `net10.0`, LTS), e.g. from the Microsoft apt feed. Thanks to `RollForward=Major` (`Directory.Build.props`), a source build also runs on a
  newer major runtime, but not on .NET 8.
- Do **not** use the **snap** SDK for the GUI: it bakes the old `core20` glibc loader into every apphost,
  which makes SkiaSharp (Avalonia) fail against the system `libfontconfig` (`GLIBC … not found`). The
  daemon (no Skia) would run under snap.
- The Linux **GUI** needs **libicu** (package `libicu<version>`, e.g. `libicu72` on Debian 12, `libicu74` on Ubuntu 24.04);
  desktop systems have it, minimal installs may not. The `.deb` recommends it. The daemon runs without it.
- Linux hardware access (hwmon modules, driver flags) is covered in [docs/HARDWARE.md](HARDWARE.md).

## Build & run locally

```bash
dotnet build                                        # build everything
dotnet test                                         # test suite

# Daemon CLI (all platforms; 'help' lists every command):
dotnet run --project src/LinFan.Daemon -- list      # list sensors & fans
dotnet run --project src/LinFan.Daemon -- monitor   # live RPM/temperatures (Ctrl+C)
dotnet run --project src/LinFan.Daemon -- init      # generate a starter config from the hardware (not while a daemon runs)
dotnet run --project src/LinFan.Daemon -- run       # control loop + IPC server (dry run without root)
# As root: build first (dotnet build), then run the DLL against the service's configuration (see below).
cli="sudo LINFAN_CONFIG=/etc/linfan/config.json dotnet src/LinFan.Daemon/bin/Debug/net10.0/LinFan.Daemon.dll"
$cli calibrate <fanId>  # measure start-up point (root)
$cli set <fanId> 128    # set PWM (with watchdog)
$cli auto <fanId>       # back to hardware auto mode (full speed where the fan has none)
$cli restore            # every fan back to hardware auto mode
# 'calibrate', 'set' and 'init' refuse (exit 3) while a daemon runs - stop the service first; 'calibrate' ends with exit 4 when it
# discards a measurement whose speed did not follow the PWM. 'auto'/'restore' always run,
# but next to a daemon they only last until its next write.

# IPC client (talks to a running 'run'):
dotnet run --project src/LinFan.Daemon -- monitor-ipc  # live snapshots from the daemon (Ctrl+C)
dotnet run --project src/LinFan.Daemon -- reload       # make the daemon re-read the config

# GUI (no root) - connects to the running daemon ('run'); otherwise shows it as unreachable:
dotnet run --project src/LinFan.App
```

## Enabling PWM writes (Linux: root + possibly a driver flag)

Reading sensors/speeds works without root; **writing PWM requires root**. Some drivers additionally
lock writes by default:

- **ThinkPad (`thinkpad_acpi`):** unlock fan control first:
  ```bash
  # permanent (survives reboots):
  echo 'options thinkpad_acpi fan_control=1' | sudo tee /etc/modprobe.d/thinkpad_acpi.conf
  # active immediately without a reboot:
  sudo modprobe -r thinkpad_acpi && sudo modprobe thinkpad_acpi fan_control=1
  # verify (must be 'Y'):
  cat /sys/module/thinkpad_acpi/parameters/fan_control
  ```

**Start the daemon as root** - build as your user first, then run the DLL with `sudo` (not
`sudo dotnet run`, which creates root-owned `obj/bin`). Point it at the service's configuration with
`LINFAN_CONFIG`; do not pass your `HOME` along - root would then write its config and log into a folder your account
controls:

```bash
dotnet build
sudo LINFAN_CONFIG=/etc/linfan/config.json dotnet src/LinFan.Daemon/bin/Debug/net10.0/LinFan.Daemon.dll run
```

The loop then reports `dryRun=False` and writes PWM for real (`[Applied]` instead of `[DryRun]`). Config and log
(`/etc/linfan/config.json`, `/etc/linfan/logs/`) are the ones the installed service uses; stop the service first,
next to it the manual daemon exits with code 3 (see "One daemon at a time" below).

**Fail-safe / back to auto:** Ctrl+C restores hardware auto mode; `restore` does it from the CLI (the systemd
unit runs it after every stop, a crash or kill included). As a last resort, reboot - the
firmware takes the fans back at boot. Do not write `pwmN_enable` by hand: its values mean different things per driver
(on nct6775 `2` is a thermal-cruise mode with often useless targets). On ThinkPads, `thinkpad_acpi` also reverts to auto
on its own after about 120 s without an update.

## Install as a service (Linux, autostart at boot)

Instead of starting the daemon by hand, a script installs it as a **systemd service** (runs as root at
boot) and adds a **GUI entry** to the app menu:

```bash
./packaging/install.sh        # call without sudo - it elevates the necessary steps itself
```

The script publishes the daemon + GUI to `/opt/linfan`, installs the unit, enables and (re)starts it,
and adopts any existing configuration. Then:

```bash
journalctl -u linfan-daemon -f          # live service logs
systemctl status linfan-daemon          # status
sudo systemctl stop linfan-daemon       # stop
./packaging/uninstall.sh                # remove again (config stays)
```

The app shows the service's log live as well (Settings › Diagnostics, with "Save diagnosis …" for a bug report: logs,
versions, state and configuration as a ZIP, home folder, user and computer names replaced). Common problems and how to report one:
[TROUBLESHOOTING.md](TROUBLESHOOTING.md).

- **Shared config path:** the service uses `LINFAN_CONFIG=/etc/linfan/config.json` (set by the unit).
  `LINFAN_CONFIG` overrides the path in general; without it the dev default
  `~/.config/linfan/config.json` applies. Daemon, GUI (via IPC), and CLI thus use the same file.
- **Socket:** the service listens on `/run/linfan/linfan.sock`; the GUI probes the socket paths
  automatically (`LINFAN_SOCKET` → `$XDG_RUNTIME_DIR/linfan.sock` → `/run/linfan/linfan.sock`), so it
  finds the root daemon without any configuration.
- **Access control:** the root daemon restricts the socket to the **`linfan` group** (mode `0660`), so
  only its members - not every local account - can send control commands. `install.sh` creates the group
  and adds you automatically; **log out and back in** (or `newgrp linfan`) for it to take effect. To grant
  another user later: `sudo usermod -aG linfan <user>`. If the group is missing the socket stays
  root-only and the GUI reports that access to the background service is denied.
- **ThinkPad prerequisite:** `thinkpad_acpi fan_control=1` (see above), otherwise the service runs
  read-only; the app's overview, the service log and `LinFan.Daemon list` then show a notice with the fix.
- **GUI autostart at login (optional):** switch on *Start with the system* in Settings › Program (it writes
  `~/.config/autostart/linfan.desktop`). With *Start in the notification area only* the entry starts LinFan with
  `--minimized`: no window, only the tray icon; where there is no notification area it starts minimized instead.
- **Sandbox:** the unit confines the root daemon to what it needs - sysfs, `/run/linfan`, `/etc/linfan` - with no
  network and only `CAP_CHOWN`/`CAP_DAC_OVERRIDE` (`systemd-analyze security linfan-daemon` shows the rest). `/home`
  and `/root` are hidden from it, so the .NET runtime the framework-dependent unit starts must live outside them
  (`/usr/bin/dotnet` from the distribution or Microsoft feed; not a snap and not `~/.dotnet`). If a hwmon driver of yours
  refuses a write under the sandbox, the journal shows it - please report it with the driver name.
- **One daemon at a time:** a second daemon that finds the socket held exits with code 3 and leaves the fans to the
  running one - `sudo … run` while the service runs, or the service started while a manual root daemon runs (the unit
  then neither restores nor restarts). If the running daemon is stopped or stuck, the fans go to hardware auto first.

## Build and install the Windows service yourself

With a release, use the installer instead (see [Install a release](#install-a-release)).

The daemon runs as a **Windows service (LocalSystem)** - writing PWM via LibreHardwareMonitor and its
PawnIO driver requires admin. **Install [PawnIO](https://pawnio.eu) first** (2.0 or newer): without it LinFan sees
only graphics cards and USB fan controllers, not the mainboard's fans. **Nothing is built** on the target PC: the `win-x64` build is self-contained (runtime
included, no .NET SDK needed). Build from the Linux/dev machine (cross-publish; Git Bash works too):

```bash
bash packaging/publish-bin.sh artifacts/LinFan-win-x64/App "" win-x64
find artifacts/LinFan-win-x64 -name '*.pdb' -delete   # optional: debug symbols, not needed at runtime
```

The daemon and the GUI end up in one `App` folder, sharing one .NET runtime. Copy the
`artifacts/LinFan-win-x64` folder to the Windows PC, then install from a PowerShell started
**as administrator**. Without `-Source` the script only installs from a repository checkout's
`artifacts\LinFan-win-x64` (or, in a release ZIP, from the folder it sits in), so point it at a copied build:

```powershell
# -ExecutionPolicy Bypass: the scripts are unsigned, and Windows runs no unsigned script by default
powershell -ExecutionPolicy Bypass -File .\packaging\windows\Install-LinFan.ps1 -Source C:\path\to\LinFan-win-x64   # service + Start-menu entry
powershell -ExecutionPolicy Bypass -File .\packaging\windows\Uninstall-LinFan.ps1   # remove again (config stays)
```

Alternatively, a **one-click installer** from `packaging/windows/linfan.iss` (Inno Setup 6, compiled on
Windows) - it bundles the build and calls the same scripts. Details: `packaging/windows/README.md`.

- Both scripts **close a running GUI** from the install directory first - it holds `App\*.dll`, which
  Windows would not let them overwrite or delete. Unsaved editor changes are lost; start the GUI again
  from the Start menu afterwards.
- **Log out and back in once after the first install.** Access to the pipe is restricted to the local
  group `LinFan Users`, which the installer creates and adds you to - and Windows only applies group
  membership at sign-in. Until then the GUI reports that access to the service is denied, although it is
  running (same situation as the `linfan` group on Linux). The setup offers a restart for that.
- **Unattended installs** need `/NORESTART` (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`): without it a first install
  restarts Windows without asking. Exit codes and details: `packaging/windows/README.md`.
- **Updating from inside LinFan:** on a copy installed by the setup, Settings › Program (and the update notice) offers
  **Install update** when a newer release exists. A click downloads that release's `LinFan-Setup-<version>-win-x64.exe`
  from GitHub, checks its size and SHA256 against the release, and runs it without questions (a progress window only).
  Windows asks for permission once; LinFan closes for the installation and starts again by itself. The setup must be
  signed by SignPath Foundation, or be unsigned while the running LinFan is unsigned too, and its version resource must
  name LinFan and this release - otherwise it is never run, and the button then points to the release page. Copies not installed by the setup (ZIP, scripts, a dev build) only get the
  release page button; there, download the setup from the release page, verify it (see below) and run it.
- Start the **GUI** as a **normal user** (Start menu → "LinFan"), **not** as admin - it connects to the
  service over the named pipe `\\.\pipe\linfan`.
- **Machine-wide config** under `%ProgramData%\linfan\config.json`, so the SYSTEM service and the user
  GUI see the same file (daemon = sole writer).

### "Windows protected your PC" (SmartScreen)

The Windows binaries are **not code-signed yet**, so SmartScreen shows a blue dialog on the first run of
a download and the UAC prompt says *Unknown publisher*. That is a statement about the missing signature,
not about the file - an unsigned installer has no reputation to look up, and every new release starts
from zero.

To continue: **More info → Run anyway**. Nothing is silently blocked; the dialog only hides the button
behind that link.

Verify the download first - the release page carries a `SHA256SUMS.txt` next to the assets:

```powershell
Get-FileHash .\LinFan-Setup-<version>-win-x64.exe -Algorithm SHA256   # compare with SHA256SUMS.txt
```

```bash
sha256sum -c SHA256SUMS.txt --ignore-missing   # Linux/macOS, or Git Bash on Windows
```

A matching hash proves the download arrived intact - it rules out a corrupted transfer or a tampered
mirror, but not a compromised release page itself. Only a signature would additionally prove **who**
built the file; that is planned - the application to SignPath is pending (see the code signing policy in the
[README](../README.md#code-signing-policy)). Until a release says it is signed, its files are not.

## Run on macOS (no service yet)

There is no `launchd` daemon yet - the daemon is started by hand:

```bash
dotnet run --project src/LinFan.Daemon -- monitor   # read-only, no root, no daemon needed

# Full control: daemon as root in one terminal, GUI (as your user) in another.
dotnet build                                                          # as your user, so obj/bin stay yours
sudo dotnet src/LinFan.Daemon/bin/Debug/net10.0/LinFan.Daemon.dll run  # binds /Library/Application Support/linfan/linfan.sock
dotnet run --project src/LinFan.App                                   # GUI connects over IPC
```

Reading needs no root; **fan control needs `sudo`** (SMC writes are privileged). The root daemon makes the
socket reachable only for the invoking user (via `SUDO_UID`, mode `0600`). Do **not** `sudo` the GUI.

Not `sudo dotnet run`: it would leave `obj/bin` owned by root, as on Linux.

## Packaging

| Platform  | Format                                                                  | Privilege setup               |
|-----------|-------------------------------------------------------------------------|-------------------------------|
| Linux ✅  | binary tarball, `.deb`, self-extracting `.run` + systemd unit (`packaging/linux/`) | systemd service    |
| Windows ✅| Inno Setup `.exe`, ZIP + PowerShell service scripts (`packaging/windows/`) | Windows Service (LocalSystem) |
| macOS     | *(target)* `.app` + LaunchDaemon, signed/notarized                      | SMJobBless / XPC              |

Releases (tarball, ZIP, and the installers) are built by CI from a version tag and published on the
GitHub releases page.
