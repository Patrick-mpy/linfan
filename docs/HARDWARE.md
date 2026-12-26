# LinFan - Hardware Access & Calibration

All platform code lives behind `ISensorBackend` / `IFanController` in
`LinFan.Hardware.{Linux,Windows,Mac}` (contract: [docs/ARCHITECTURE.md](ARCHITECTURE.md) §6).
Installation & operation: [docs/INSTALL.md](INSTALL.md).

## 1. Platform-specific access

### 1.1 Linux (priority)

- **Interface:** the kernel `hwmon` subsystem via `sysfs` (`/sys/class/hwmon/hwmonX/`).
  - `fanN_input` → current speed (RPM), **world-readable** (reading without root).
  - `pwmN` → control value 0-255 (writing → **root**).
  - `pwmN_enable` → 1 = manual mode (must be set to be able to control).
  - `tempN_input` → temperature (m°C).
- **Required kernel modules** (depending on mainboard/CPU):
  - Super-I/O chips: `nct6775` (Nuvoton), `it87` (ITE), `f71882fg` (Fintek).
  - CPU: `coretemp` (Intel), `k10temp` / `zenpower` (AMD).
  - Drives: `drivetemp` (SATA), NVMe via `nvme` sysfs.
  - GPU: `amdgpu` (hwmon). NVIDIA's proprietary driver has no hwmon interface and LinFan does not use NVML, so with
    that driver it sees neither the card's fans nor its temperature.
- **lm-sensors** (`sensors-detect`, `sensors -j`) helps find and load the right modules and to compare readings.
  LinFan names a missing Super-I/O driver itself and loads it from the setup assistant or Settings › Diagnostics
  (`LinFan.Daemon load-driver` as root: tries nct6775, it87, nct6683, w83627ehf, f71882fg and records the one that finds
  a chip in `/etc/modules-load.d/linfan.conf`). Out-of-tree drivers it only names.
- **Pitfalls:**
  - Many newer boards (Gigabyte/ASUS/MSI) need the **out-of-tree driver** `it87` (frankcrawford/it87)
    or `nct6687d`, because the mainline driver does not know the chip.
  - Sometimes `acpi_enforce_resources=lax` is required as a kernel parameter so the module may claim the
    chip (ACPI conflict).
  - `thinkpad_acpi` without `fan_control=1` refuses every fan write with EPERM, root's included - `access(2)`
    still reports the file as writable. LinFan reads the module parameter and shows the fan as read-only, with the
    reason and the fix.
- **Privilege model:** the daemon runs as a root systemd service; the GUI runs as the user and reaches it over a socket
  restricted to the `linfan` group. (No setuid, no polkit.)

### 1.2 Windows

- **No** public API for Super-I/O chips → you need a **kernel driver** for ring-0 access to I/O ports &
  PCI config.
- **LibreHardwareMonitorLib** solves this: it contains chip-specific drivers for ITE/Nuvoton/Fintek, CPU
  and GPU temps. Fan control via `Control.SetSoftware(percent)`. Since 0.9.6 it reaches the mainboard's sensor chip
  and the CPU through the signed **PawnIO** driver, which LinFan does not install yet.
- **Requirements/risks:**
  - **PawnIO must be installed** ([pawnio.eu](https://pawnio.eu); FanControl and LibreHardwareMonitor install it too),
    version 2.0 or newer. Without it only graphics cards and USB fan controllers show up; the service's log and
    `LinFan.Daemon list` say so at start, and the GUI shows a card with a link to pawnio.eu in Settings › Diagnostics.
  - The service runs **as administrator** (LocalSystem) to use the driver.
- **Discovery filter:** LHM's Intel "… Distance to TjMax" sensors are skipped - their value is TjMax − T and
  falls as the CPU heats up, so as temperatures they would pull CPU averages (and fan speeds) down.
- Covers most Super-I/O chips on desktop mainboards.
- **Nuvoton NCT6683D, NCT6686D and NCT6687D (also NCT6687D-R):** LibreHardwareMonitorLib 0.9.6 does not return these
  chips' fans correctly to the board's automatic control - the library reports them as automatic while they stay at
  a fixed manual speed. LinFan therefore never hands a fan it has controlled on these chips back to automatic: it sets
  the fan to 100 % instead, when the service stops, on over-temperature and when the fan is switched to hardware auto.
  That 100 % lasts until LinFan drives the fan again (a curve) or the PC restarts; after a service restart the app may
  show such a fan as hardware auto while it runs at 100 %. Fans LinFan never controlled stay on the board's automatic
  control. After updating LinFan from an earlier version, restart the PC on such a board; a fixed LibreHardwareMonitor
  release will lift the 100 % rule.
- **Winbond W83627, W83667 and W83687 (W836XX):** the same rule applies. LibreHardwareMonitorLib 0.9.6 never restores
  these chips' fans, so a fan LinFan controlled stays at its last speed. The affected chips are W83627DHG (and DHG-P),
  W83627EHF, W83627HF, W83627THF, W83667HG (and HG-B) and W83687THF. After updating LinFan, restart the PC on such a board.
- **USB fan controllers** (for example NZXT Kraken, Razer PWM PC Fan Controller):
  LibreHardwareMonitorLib 0.9.6 has no automatic mode for them - its hand-back sends a fixed value or nothing. LinFan
  never calls it on these controllers. A fan it controlled goes to 100 % on every hand-back and stays there until LinFan
  drives it again or the controller loses power; a fan it never controlled is left as the controller has it, unless an
  earlier LinFan process crashed - then every such fan goes to 100 %. A start warning names the device. NZXT GRID+ V3:
  the library itself sets its fans to 40 % whenever it opens the device (each LinFan start, `list`, `hwdump`).
- **Read-only:** AMD Radeon graphics fans - the library drives them only through an interface that current drivers
  ignore, so the driver keeps the fan - and ARCTIC Fan Controllers, whose driver can stop the controller's other fans
  with its first write. LinFan shows both, but does not drive them.

### 1.3 macOS (best effort)

- **Interface:** IOKit/SMC via P/Invoke - per fan the speed, minimum, maximum, target and mode keys (`F*Ac`, `F*Mn`,
  `F*Mx`, `F*Tg`, `F*Md`). Temperatures come from a curated list of SMC keys, so some sensors may be missing.
- Reading needs no root; control needs `sudo` (SMC writes are privileged). A fan without target and mode keys is
  read-only. There is no `launchd` service yet - see [INSTALL.md](INSTALL.md#run-on-macos-no-service-yet).
- Validated on an M2 Pro; Intel Macs use the same code path but are untested.

### Summary

| Platform | Read        | Control (PWM)     | Privilege to control |
|----------|-------------|-------------------|----------------------|
| Linux    | sysfs/hwmon | sysfs `pwmN`      | root (systemd)       |
| Windows  | LHM         | LHM `SetSoftware` | administrator        |
| macOS    | IOKit/SMC   | SMC `F*Tg`/`F*Md` | root (`sudo`; no LaunchDaemon yet) |

"Not controllable" is a **regular state**, not an error - the UI shows such channels as read-only.

## 2. Libraries & dependencies

### NuGet (App/Core - all platforms)

| Package                                                     | Purpose                                     | License |
|-------------------------------------------------------------|---------------------------------------------|---------|
| Avalonia (Desktop, Themes.Fluent, Fonts.Inter)              | GUI framework - the charts are drawn with it too | MIT |
| CommunityToolkit.Mvvm                                       | controllers (observable properties, commands) | MIT   |
| Microsoft.Extensions.Hosting (+ Systemd, WindowsServices)   | daemon, service lifetime, logging           | MIT     |
| System.Text.Json                                            | persistence (in the framework)              | MIT     |

The daemon's file log is LinFan's own provider on `Microsoft.Extensions.Logging` - no logging library.

### NuGet (hardware Windows)

| Package                 | Purpose                            | License |
|-------------------------|------------------------------------|---------|
| LibreHardwareMonitorLib | Super-I/O/CPU/GPU (via PawnIO)     | MPL-2.0 |

### Linux - system requirements (not NuGet libs, but kernel/distro)

- A running `hwmon` subsystem + matching kernel modules (see §1.1).
- `lm-sensors` (recommended, for `sensors-detect`/fallback).
- possibly the out-of-tree driver `it87` / `nct6687d` (DKMS).
- systemd (for the privileged service).
- glibc 2.27 or later; a .NET 10 runtime or newer (or a self-contained build → no runtime needed).

### Windows - requirements

- Windows 10 or 11, x64.
- The **PawnIO** driver, version 2.0 or newer ([pawnio.eu](https://pawnio.eu)) - LinFan's setup does not install it (winget installs it as a dependency). Without
  it only graphics cards and USB fan controllers show up.
- The service runs as LocalSystem (installed by the setup or `Install-LinFan.ps1`).

### macOS - requirements

- macOS 15 or later (.NET 10).
- IOKit (system framework), called directly via P/Invoke - no native helper.
- Not there yet: a LaunchDaemon for autostart, code signing and notarization.

## 3. Onboarding / calibration flow

1. Discover the sensors and the PWM channels; channels the backend cannot write show as read-only, with the reason.
2. Per controllable fan, couple its speed sensor: drive this fan, throttle the others, take the tachometer that
   responds. A fan without one is skipped ("no tacho") - a calibration needs a speed sensor of its own.
3. Calibrate it: let it run out at PWM 0 - a fan still turning there is tried at PWM 3, 5, 8 and 13 and the ramp
   starts at the first that stops it (some fans run fast at a duty of 0) -, ramp the control value in steps to 100 %,
   measure the RPM once it is steady → the PWM→RPM samples and the start-up point, stored with the speed sensor they
   were measured with. A series whose speed does not follow the PWM (another fan's sensor) is discarded. The
   calibration also records whether the fan stood still, and at which PWM it first did (the stop PWM) - the silent
   stop needs it. Calibrations made by an older version lack it: calibrate such fans again.
4. The fan being measured is selected in the assistant: a click in the case schema places it. Every fan can be named
   there and left to hardware auto ("Controlled by LinFan" off - then it is not calibrated); a pump always stays on.
5. Then propose three profiles (silent / balanced / performance) - with a curve per role (CPU, GPU, intake,
   exhaust) where the fans' positions are known, else driven by one primary sensor. The sensors are saved without a
   step of their own: grouped by their driver, those without a reading hidden.

Every step is also available per fan afterwards, under Settings › Fans: calibration, identification
(pulse the fan to see which one it is), and coupling a speed sensor - the last one drives the fan up
while throttling the others and assigns the tachometer that responds.

Afterwards the service keeps checking: a fan whose speed stays clearly off its calibration for a minute, one that stands
still although it should turn, or one that was calibrated with another speed sensor than it uses now, gets a notice -
in the overview and at the fan in the settings. A fan held below its start point on purpose is not judged. The device behind each fan and sensor is remembered too, so a replaced graphics card, drive or Wi-Fi card
is noticed; a case fan swapped on the same header only shows through the speed check.

**Silent stop** ("Stop at 0 %", per fan or per mounting position under Settings › Fans, or for a curve's fans in the curve editor) lets a calibrated fan stop while
its curve is at 0 %. Which fans qualify, the restart check and the fail-safe are described in
[docs/ARCHITECTURE.md](ARCHITECTURE.md) §7. Calibrations made by an older version qualify only after calibrating again.

**Water-cooling pumps** ("Water pump" under Settings › Fans › Advanced, or in the setup assistant) are never run below
30 % and never handed to hardware auto: a pump without a curve stays at full speed, and so does every pump when the
service stops. A pump that stands still sends every fan to full speed, and it stays at full speed until you acknowledge it
on the overview. This protection has been tested with a case fan standing in for a pump, not yet with a real pump. What
the board's firmware does with the header once the LinFan service no longer runs is up to the board - as a backup,
set the pump header to full speed (or a fixed duty) in the BIOS.

![Fan settings: fans in one section per mounting position, each with a "stop at 0 %" option, each row with live speed, a switch to leave the fan to LinFan or the hardware, hardware path, an identify button and a position menu; the CPU fan's advanced part is open in two blocks - the power range as one slider with two handles, the calibrated start point marked on it, min/max steppers with their raw PWM and a stop-at-0 % switch; a "control manually" switch, and the current power and live speed beside the slider; calibration & tach with the coupled speed sensor and the start point, each with a status mark, and the recalibrate and couple buttons; and a choice of whether a fan or a water pump is connected](images/settings.jpg)

> During calibration keep the **safety limit** active (on over-temperature immediately fall back to
> 100 % or hardware auto mode). Fail-safe details: [docs/ARCHITECTURE.md](ARCHITECTURE.md) §7.
