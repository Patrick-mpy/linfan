# <picture><source media="(prefers-color-scheme: dark)" srcset="src/LinFan.App/Assets/linfan-logo-horizontal-dark.svg"><img src="src/LinFan.App/Assets/linfan-logo-horizontal.svg" alt="LinFan" height="56"></picture>

Cross-platform fan control for **Linux, Windows, and macOS** - modern, minimal, open source.

LinFan reads temperature sensors and fans, calibrates them automatically on first start, and drives fan speed with freely definable curves (temperature → power). A background service with administrator rights does the fan control and falls back to safe speeds if anything goes wrong; the app itself runs as a normal user and talks to that service.

![LinFan overview in each of its seven themes in turn - dark, light, terminal, blueprint, cockpit, brutal and high contrast, then dark in violet, light in emerald, terminal in orange, blueprint in pink and cockpit in indigo as accent colours: status tiles with the notices that need attention below them, one control loop row per airflow curve, temperature tiles per sensor group and the fan table](docs/images/themes.gif)

<details>
<summary><b>More screenshots</b> - overview, profiles & curves, fan settings</summary>

<br>

![Overview: status tiles with the notices that need attention listed below them, one control loop row per curve (input temperature with its history, a mini curve with the approximate output, the fans it drives, an on/off switch), temperature tiles per sensor group, and a fan table with power, speed, history and what controls each fan](docs/images/overview.jpg)

![Profiles & curves: the silent, balanced and performance profiles from the setup assistant as a tree with the running one marked and its airflow curves below, and the curve editor with a spline curve of five draggable points, the live operating point inside the hysteresis band, the assigned fans' lower power limit shaded, source sensors in collapsible sections per group, segmented controls for mix and shape, steppers for hysteresis and smoothing, and the fans on this curve grouped by position](docs/images/curves.jpg)

![Fan settings: fans in one section per mounting position, each with a "stop at 0 %" option, each row with a drag handle, a selection checkbox, live speed, a switch to leave the fan to LinFan or the hardware, hardware path, an identify button and a position menu; the CPU fan's advanced part is open in two blocks - the power range as one slider with two handles, the calibrated start point marked on it, min/max steppers with their raw PWM and a stop-at-0 % switch; a "control manually" switch, and the current power and live speed beside the slider; calibration & tach with the coupled speed sensor and the start point, each with a status mark, and the recalibrate and couple buttons; and a choice of whether a fan or a water pump is connected](docs/images/settings.jpg)

</details>

## Features

- **Read** fans (RPM) and temperature sensors, live in the overview - with each curve's control loop, the
  notices that need attention, and what is driving every fan right now.
- **Auto-calibration** on first start: couples each fan to its speed sensor, then ramps it 0→100 % to find the
  start-up point and the PWM→RPM characteristic. Calibrate all fans, or the ones you tick, from Settings › Fans.
  Fans calibrated by an older version should be calibrated again (the overview suggests it).
- **Silent stop:** a calibrated fan can stop while its curve is at 0 % (per fan, per mounting position in
  Settings › Fans, or for all fans of a curve in the curve editor). It is restarted with a kick and checked to turn,
  and above 0 % it runs at least at its start point; where a fan cannot stop safely (pumps, fans that never stood
  still during calibration) it keeps running at its minimum.
- **Curve editor** as a graph: temperature → power, draggable points, hysteresis, smoothing against
  short temperature spikes, live operating point, the assigned fans' power limits; new curves start from
  templates. A curve can be assigned to one or more fans. Every edit can be undone and redone.
- **Airflow auto-tune:** derives a pressure balance and role curves (CPU, GPU, intake, exhaust) from the fans' mounting
  positions - in a tower, server / rack, laptop or open-bench case.
- **Profiles** (e.g. silent / performance) with their own curves, switchable from the profile menu in the
  header - also with unsaved changes, which you apply or discard on the way.
- **Manual mode** per fan (slider), rename fans/sensors, group sensors (or let LinFan group them by
  driver), set each fan's mounting position. The setup assistant can mark an empty mainboard header "Not connected",
  which keeps it out of the airflow analysis.
- **Notices replaced hardware** (another graphics card, drive or Wi-Fi card under the same entries) and fans that no
  longer match their calibration - e.g. a swapped case fan - and offers to keep the settings, recalibrate, or set
  the device up as new.
- **Themes:** light, dark, terminal, high contrast, blueprint, brutal and cockpit, each with its own or a chosen accent
  colour (presets or a colour picker) - terminal, blueprint and cockpit take on its hue entirely; English and German.
- **Fail-safe:** over-temperature, a crash, or shutdown → fans to hardware auto / 100 %.
- **Update notice:** on start the app asks GitHub whether a newer release exists - the only network access LinFan makes
  on its own; switch it off in Settings › Program. On Windows, **Install update** downloads the new setup from GitHub
  only when you click it, checks it against the release (SHA256, version, and the signature once releases are signed),
  and installs it after one Windows prompt - LinFan then starts again by itself.

## Quick start

### Install a release

Grab the asset for your platform from the
[releases page](https://github.com/Patrick-mpy/linfan/releases):

```bash
# Debian/Ubuntu
sudo apt install ./linfan_<version>_amd64.deb

# any other distro - self-extracting installer (elevates itself, no sudo needed):
chmod +x LinFan-Setup-<version>-linux-x64.run && ./LinFan-Setup-<version>-linux-x64.run

# or: unpack the tarball and run the same installer script
tar xzf linfan-<version>-linux-x64.tar.gz && ./linfan-<version>-linux-x64/packaging/linux/install-bin.sh
```

On **Windows**, install [PawnIO](https://pawnio.eu) first - without it LinFan sees only graphics cards and USB fan
controllers, not the mainboard's fans. Then run `LinFan-Setup-<version>-win-x64.exe` (or unpack the ZIP and, in a PowerShell started as administrator, run
`powershell -ExecutionPolicy Bypass -File .\win\Install-LinFan.ps1`). Every download route installs the background service and adds you
to the group that may talk to it (`linfan` on Linux, `LinFan Users` on Windows) - **log out and back in once**, then start
"LinFan". Details - privileges, service,
uninstall - in **[docs/INSTALL.md](docs/INSTALL.md)**.

Once the first submissions are accepted, the same releases are also available from **winget**
(`winget install LinFan.LinFan`, Windows) and the **AUR** (`yay -S linfan-bin`, or any AUR helper, Arch-based distros).
The AUR package does not enable the service - its install message says how.

### Build from source

```bash
dotnet build                                     # build everything
dotnet test                                      # test suite

dotnet run --project src/LinFan.Daemon -- list   # list sensors & fans
dotnet run --project src/LinFan.Daemon -- run    # control loop + IPC server (dry run without root)
dotnet run --project src/LinFan.App              # GUI (no root) - connects to a running daemon
```

**Writing PWM for real requires root/admin** (on Linux possibly a driver flag such as
`thinkpad_acpi fan_control=1`); in normal operation the daemon runs as a systemd/Windows service. The
full guide - privileges, service installation, Windows, and the manual macOS start - is in
**[docs/INSTALL.md](docs/INSTALL.md)**.

## Documentation

- **[docs/INSTALL.md](docs/INSTALL.md)** - installation & operation (Linux, Windows, macOS), privileges, service.
- **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)** - MVC layers, IPC contract, fail-safe, data model.
- **[docs/HARDWARE.md](docs/HARDWARE.md)** - platform-specific hardware access, calibration, dependencies.
- **[docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md)** - common problems, and how to send us a diagnosis.
- **[CHANGELOG.md](CHANGELOG.md)** - release history.

## Tech stack

| Area              | Choice                                    |
|-------------------|-------------------------------------------|
| Language / runtime| C# 14 / .NET 10 (LTS)                     |
| GUI               | Avalonia UI 12 (Fluent theme)             |
| Controller        | CommunityToolkit.Mvvm                     |
| Hardware Linux    | direct `sysfs`/`hwmon` access             |
| Hardware Windows  | LibreHardwareMonitorLib (MPL-2.0)         |
| Hardware macOS    | IOKit/SMC via P/Invoke                    |
| Persistence       | System.Text.Json                          |
| Service / logging | Microsoft.Extensions.Hosting / Logging    |

The platform-specific hardware access (the core of the project) and the full dependency list are in **[docs/HARDWARE.md](docs/HARDWARE.md)**.

## Known issues

Something not working? **[docs/TROUBLESHOOTING.md](docs/TROUBLESHOOTING.md)** covers the common problems and how to
report one.

- **macOS:** Intel Macs are untested (same code path, validated only on an M2 Pro), there is no `launchd`
  service yet (start the daemon manually), and temperature sensors come from a curated key list, so some
  may be missing - open a *Hardware support* issue with your model and the `list` output.
- **Group membership needs a re-login (Linux and Windows).** Until you log out and back in, the GUI
  reports that access to the background service is denied, although it is running.
- **Some sensor channels report intermittent read errors** (e.g. ThinkPad EC, `EIO`) - they show as a
  missing value; the control loop and the watchdog keep running.
- **The Windows binaries/installer are unsigned** - SmartScreen warns on first run (*More info → Run
  anyway*); verify the download against `SHA256SUMS.txt` on the release page, see
  **[docs/INSTALL.md](docs/INSTALL.md#windows-protected-your-pc-smartscreen)**.

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by
[SignPath Foundation](https://signpath.org/).

**Status:** signing through the SignPath Foundation is not active yet. Until it is switched on for a release, the
Windows files are unsigned (see *Known issues*); the release notes say when a release is signed.

What is signed: the Windows executables `LinFan.App.exe` and `LinFan.Daemon.exe` (inside the setup and the ZIP) and
the setup `LinFan-Setup-<version>-win-x64.exe` itself. They are built from this repository by the
[Windows release workflow](.github/workflows/windows-release.yml) on GitHub-hosted runners, and only that build is
submitted for signing. Every signing request is approved by hand.

Roles:

- Committers and reviewers: [Patrick Machynia](https://github.com/Patrick-mpy)
- Approvers: [Patrick Machynia](https://github.com/Patrick-mpy)

Changes from outside contributors are reviewed by a committer before they are merged.

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user
or the person installing or operating it - with one exception, the **update notice**: when the app starts (or when you
click *Check now*), it asks GitHub's public API (`api.github.com`) for the latest LinFan release. The request carries
no data about you, your computer or your hardware; GitHub sees your IP address and the user agent
`LinFan-UpdateCheck`, as with any web request, and
[GitHub's privacy statement](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement)
applies. Nothing is downloaded or installed. Switch it off in **Settings › Program**.

The background service never uses the network (on Linux its systemd unit takes network access away from it). A
diagnosis ZIP (**Settings › Diagnostics**) is only written when you ask for it, and leaves your computer only if you
send it yourself.

## Contributing

Issues and pull requests are welcome - **[CONTRIBUTING](.github/CONTRIBUTING.md)** has the setup, quality gates, and conventions. Before a PR, please keep the quality gates listed there green. For vulnerabilities, please follow the **[security policy](.github/SECURITY.md)** instead of opening a public issue.

## License

**GNU General Public License v3.0 or later** (`GPL-3.0-or-later`) - full text in [LICENSE](LICENSE).
Copyright © 2026 Patrick Machynia. Distributed **without any warranty**. The dependencies are GPLv3-compatible (Avalonia, CommunityToolkit.Mvvm: MIT; LibreHardwareMonitorLib: MPL-2.0).
