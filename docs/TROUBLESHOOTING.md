# LinFan - Troubleshooting & reporting a problem

What to check when LinFan does not do what you expect, and how to send us the details when you want help.
Installation: [INSTALL.md](INSTALL.md) · hardware and drivers: [HARDWARE.md](HARDWARE.md).

## 1. What LinFan already tells you

- **The overview** lists the notices that need attention below the status tiles - a fan that is read-only, a missing
  sensor driver, replaced hardware, a fan that should be calibrated again. Most of them say what to do.
- **Settings › Diagnostics** shows the service's log live, the paths of the configuration and the log files, and a
  card for a missing driver (Linux: a sensor driver it can load for you; Windows: PawnIO).
- **Settings › Program** shows the version of the app and of the service, and warns when the two differ.

## 2. Common problems

| What you see | Why | What to do |
|---|---|---|
| "Background service unreachable" | The service is not running. | Linux: `systemctl status linfan-daemon`, then `sudo systemctl restart linfan-daemon`. Windows: `Get-Service LinFan`, then `Start-Service LinFan` in an admin PowerShell. macOS has no service yet - start the daemon by hand ([INSTALL.md](INSTALL.md#run-on-macos-no-service-yet)). |
| "Access to the background service denied" | Your account is new in the `linfan` group (Linux) or `LinFan Users` (Windows); this only counts after a new sign-in. | Log out and back in once. Still denied? Check the membership: `getent group linfan` (Linux) or `net localgroup "LinFan Users"` (Windows). |
| Windows: only the graphics card and USB fan controllers show up | PawnIO is missing or older than 2.0 - LinFan needs it to reach the mainboard. | Install [PawnIO](https://pawnio.eu), then restart the service (or the PC). |
| Linux: no mainboard fans or temperatures | The kernel driver for the board's sensor chip is not loaded. | Settings › Diagnostics offers to load it. Boards it cannot handle need an out-of-tree driver - see [HARDWARE.md](HARDWARE.md#11-linux-priority). |
| A fan shows "read-only" | The driver refuses writes - on a ThinkPad until `thinkpad_acpi fan_control=1` is set. | The notice names the reason; for ThinkPads see [INSTALL.md](INSTALL.md#enabling-pwm-writes-linux-root--possibly-a-driver-flag). |
| Linux: no fans or temperature of an NVIDIA card | The proprietary NVIDIA driver has no `hwmon` interface. | Not supported yet. |
| A fan does not follow its curve | Another fan control program (a vendor tool, FanControl) drives the same fan, or the curve asks for less than the fan's lower power limit. | Close the other program. In Settings › Fans, check the fan's power range, or calibrate it again. |
| Windows warns "Windows protected your PC" | The installer is not code-signed yet. | *More info → Run anyway*, after checking the download ([INSTALL.md](INSTALL.md#windows-protected-your-pc-smartscreen)). |

If a fan ever runs too hot or too loud and you want LinFan out of the way, stop the service (Linux
`sudo systemctl stop linfan-daemon`, Windows `Stop-Service LinFan` in an admin PowerShell). It hands every fan back to
the hardware's own control, or sets it to full speed where that is not possible.

## 3. Collect the details

### The diagnosis ZIP (the easy way)

1. Open **Settings › Diagnostics**.
2. If the problem comes and goes, switch on **Verbose logging** first - it records every control step for 30 minutes -
   and wait until the problem shows again.
3. Click **Save diagnosis …**. You get a file named like `linfan-diagnosis-20261128-1430.zip`.

Save it while the window is still open and soon after the problem: the live log holds only the last 1000 entries, and
verbose entries are kept nowhere else (`service.log` goes further back, but without them).

The ZIP contains:

| File | Contents |
|---|---|
| `info.txt` | Versions of app and service, operating system, connection state, config and log paths. |
| `state.txt` | Every sensor and fan with its current reading, power and control state. |
| `log.txt` | The service's log as the app received it, plus the app's own messages. |
| `service.log` | The service's own log file (the current and the previous one, about 2 MB), without the entries that name who connected and sent which command. Missing when the app cannot reach the service or the service is older than the app - `info.txt` says why. |
| `config.json` | Your configuration (curves, profiles, fan settings) - only while the app is connected to the service. |
| `gui.log` | Errors the app caught, if there were any. |

**Privacy:** your home folder, account name and computer name are replaced by `~`, `<user>` and `<host>`. Names you
gave fans and sensors, and the hardware names, stay in. Have a look inside before you share it.

### When the app cannot reach the service

Then the ZIP has no `service.log`, and `log.txt` holds the service's entries at most up to when the connection
dropped. Collect the log by hand - these files are **not** cleaned of names, so check them first:

```bash
# Linux
systemctl status linfan-daemon --no-pager > linfan-status.txt
sudo journalctl -u linfan-daemon -b --no-pager > linfan-journal.txt   # this boot only
sudo cat /etc/linfan/logs/linfan.log > linfan-service.log             # the service's own log file
```

```powershell
# Windows (PowerShell)
Get-Service LinFan | Format-List * | Out-File -Encoding utf8 "$HOME\Desktop\linfan-status.txt"
Copy-Item "$env:ProgramData\linfan\logs\linfan.log" "$HOME\Desktop\linfan-service.log"
```

On macOS, copy the output of the terminal the daemon runs in.

The app's own error log is `~/.config/linfan/logs/gui.log` (Linux) or `%AppData%\linfan\logs\gui.log` (Windows);
Settings › Diagnostics lists the exact paths on every system.

### When a sensor or fan is missing

The list of everything LinFan finds tells us most about your hardware. It changes no fan setting, so you can run it
while the service runs (one exception: the NZXT GRID+ V3, see [HARDWARE.md](HARDWARE.md#12-windows)):

```bash
/opt/linfan/LinFan.Daemon list > linfan-list.txt 2>&1               # Linux, release packages
dotnet /opt/linfan/LinFan.Daemon.dll list > linfan-list.txt 2>&1    # Linux, installed from source
sensors > linfan-sensors.txt 2>&1                                   # Linux, if lm-sensors is installed
```

```powershell
# Windows - PowerShell as administrator
$cli = "$env:ProgramFiles\LinFan\App\LinFan.Daemon.exe"
& $cli list 2>&1 | Out-File -Encoding utf8 "$HOME\Desktop\linfan-list.txt"
& $cli hwdump 2>&1 | Out-File -Encoding utf8 "$HOME\Desktop\linfan-hwdump.txt"   # everything the hardware library sees
```

On macOS: `dotnet run --project src/LinFan.Daemon -- list` from the source folder.

## 4. Send it to us

Open an issue on [GitHub](https://github.com/Patrick-mpy/linfan/issues/new/choose) and pick the form that fits:

- **Bug report** - something does not work as expected.
- **Hardware support** - a sensor or fan is missing, or cannot be controlled.

Drag the diagnosis ZIP (or the text files) into the form's attachment field. A good report says:

- what you did, what happened, and what you expected instead;
- whether it started after an update, a BIOS update or new hardware;
- your mainboard or laptop model.

Issues are public. If you would rather not post your diagnosis there, say so in the issue and we will find another way.
Security problems never go into an issue - see the [security policy](../.github/SECURITY.md).
