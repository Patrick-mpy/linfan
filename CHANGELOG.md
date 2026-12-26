# Changelog

All notable changes to LinFan, summarized per release. Format loosely follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versioned by SemVer,
the git tag `vX.Y.Z` is the source of truth.

Open items are tracked as GitHub issues.

## [Unreleased]

## [0.7.0] - 2026-12-26

On Windows, updates install from inside LinFan. Fans are set again right after sleep, and on Linux they no longer stay
standing when the BIOS takes them back. Calibration waits for slow fans, a curve keeps its cooling when one of its
sensors stops reading, and curve points are edited right below the graph.

### Added

- **Install an update from inside LinFan (Windows).** For a copy installed by LinFan's setup, Settings › Program and the
  update notice offer **Install update**. One click downloads the setup from GitHub, checks its size and SHA256 (and
  its signature, once LinFan is signed) and runs it: Windows asks for permission once, and LinFan starts again by itself.
  If a check fails, nothing is run and the release page is offered instead. Nothing is downloaded before the click.
- **The overview names more hardware problems:** a curve's sensor that gives no reading, a fan the hardware stopped
  reporting (Linux), and a fan header that changed between DC and PWM mode since its calibration (Linux; only for
  calibrations made with this version or later).
- **"Stop at 0 %" for all fans of a curve.** A switch in the curve editor sets it for every fan that follows the curve
  and can stop and start again safely.

### Changed

- **Curve editor: the selected point is edited below the graph.** A bar with its temperature and power, buttons to step
  through the points and one to remove it replaces the point list. Double-click still adds a point, and so does the
  Insert key. Points are filled in the curve's colour, and the selected one stands out.
- **The overview shows the temperature a curve really works with**, also while some of its sensors give no reading.

### Fixed

- **Fans are set again right after sleep (Linux and Windows).** Mainboards can lose their fan settings while the computer
  sleeps. LinFan now starts over after the wake-up: pumps run at full speed for 10 seconds, then the curves take over. A
  calibration running at that moment is canceled, and nothing it measured is saved.
- **A fan LinFan gives back to the BIOS no longer stays standing (Linux).** Some boards keep the speed they find. LinFan
  now sets a fan to 100 % right before it gives it back, as it already does on Windows. It can be loud for a minute or
  two until the board has slowed it down.
- **A curve with several sensors keeps its cooling when one of them stops reading.** Its fans no longer stop or drop
  because the missing sensor was the hottest one.
- **"Stop at 0 %" no longer stops and starts a fan over and over** when the temperature rests right where the curve
  leaves 0 %. The fan now stops only once it is cooler than that point by the curve's hysteresis.
- **Calibration waits for slow fans.** Their stored speeds were too low (up to 28 % on a test machine). A calibration
  takes about half a minute longer per fan. Existing calibrations stay valid; recalibrate a fan to correct its speeds.
- **Recalibrating a pump keeps a minimum you raised.**
- **Windows setup no longer leaves LinFan half updated.** Canceled early, it starts the old service again; if a file could
  not be replaced, it names the file and leaves the service off until setup is run again. Setup and uninstaller refuse to
  run while a LinFan daemon started by hand from the install folder is running.
- **Calibrating several fans is easier to follow.** The banner names the fan being measured, the bulk bar in Settings ›
  Fans stays in view, and closing the notice cancels the whole run instead of skipping one fan. Texts call a pump a pump,
  and the setup assistant no longer reports success for a run without any measurement.
- **A manual fan speed after a dropped connection shows the value the service holds.**
- **Texts and display:** long texts wrap instead of being cut off, the setup assistant's profile list is readable in the
  dark theme, and emptying a number field no longer shows a technical error.
- **The Debian package reports the `linfan` group only when it adds your user to it.**

## [0.6.0] - 2026-12-06

A setup assistant rebuilt around the case and its airflow, a shorter one for laptops, a live log for when something
goes wrong - calibration that no longer mistakes a start boost for a fan's speed, and case fans that may stop while
their curve is at 0 %.

### Added

- **Missing mainboard sensors are explained and can be fixed** (Linux). Most mainboard sensor chip drivers (nct6775,
  it87 …) do not load by themselves. LinFan offers to load the right one for good (it asks for the administrator
  password); the overview points to it while it is missing, and the notice can be hidden with "Don't show again".
- **Settings › Diagnostics:** the service's log, live and filterable, with verbose logging for 30 minutes on request,
  and "Save diagnosis …", one ZIP with logs, versions, state and configuration - the service's own log file included,
  without the entries that name who connected. Home folder, user and computer names are replaced in it. `"plausibilityTrace": true` in the service's `config.json` adds each fan's speed against its
  calibration to `plausibility.log`.
- **Settings › Program** replaces "Start & background" and holds the **over-temperature limit**, which the app can now
  set (60-105 °C). Where the CPU's own throttling point is known (Intel on Linux, common desktop Ryzen), it suggests a
  limit 3 °C above it, so a Ryzen 7000/9000 at 95 °C under load no longer trips the fail-safe.
- **Fans can be left to hardware auto.** A "Controlled by LinFan" switch per fan replaces hiding it: the fan stays with
  the firmware even where a profile gives it a curve, and its air still counts in the airflow analysis. Hidden fans that
  a profile gives a curve are controlled again on the first start, as they already ran on it.
- **A "Motherboard" position** for onboard fans, and **Blueprint, Brutal and Cockpit themes** with an accent colour picker.
- **Airflow role curves: "With several sensors, what counts" - Automatic or Maximum.** Automatic averages a component's sensors;
  Maximum lets the hottest one decide. The speed-sensor row names the fan that took it.
- **Silent stop: "Stop at 0 %".** A calibrated fan may stop while its curve is at 0 %, switched per fan or per mounting
  position in Settings › Fans. It restarts with a short kick and is checked to turn; one that does not runs at full speed
  until it turns, and does not stop again until it is recalibrated or the computer restarts (the overview warns when it
  does not start). Above 0 % it runs at least at its start point. The switch stays locked, with the reason, for pumps,
  fans that never stood still during calibration, and calibrations from an older version. The setup assistant presets it
  for case fans in a desktop case.
- **Calibrate all fans, or the ticked ones,** from Settings › Fans. Fans without a speed sensor are skipped; the summary
  afterwards says which fans can stop at 0 %.
- **Fans and sensors that appear while the service runs** (a fan plugged in on a bench, a driver loaded later) show up
  within seconds, and a returning fan is brought into a known state: its curve, or hardware auto (full speed where there
  is no automatic mode).
- **"Not connected" fan position** for an empty mainboard header, kept out of the airflow views. Offered only for fans
  that have not shown a speed since the window opened.
- **Curve editor crosshair** with the temperature and fan speed at the pointer.
- **Water-cooling pumps (groundwork):** a pump is never run below 30 % (its manual sliders stop there) or handed to
  firmware auto, and a stalled pump sends every fan to full speed. Any controllable fan can be marked as a pump with the
  "Water pump" switch, in the settings and in the setup assistant. The assistant asks for the marking before the first
  calibration and saves it at once; calibration, identification and coupling stay locked until the service has it, so
  no unmarked pump is run out like a fan. Tested with a case fan standing in for a pump, not yet with a real pump -
  as a backup, set the pump header to full speed in the BIOS (see docs/HARDWARE.md).
- **Calibration is logged in detail:** every step, its run-out, probes and start search go to the service log, and
  `calibrate` prints them live. The app says "Finding the start point …" while the start search runs.
- **If the LinFan service hangs on Windows, it hands the fans back and restarts itself.** When the control loop has not
  run for 30 seconds, the fans go to their safe state and the service ends, so Windows starts it again about 3 seconds
  later. A sleep or hibernation does not count as a hang.

### Changed

- **Settings › Fans: the separate "Test" block is gone.** Manual control moved into "Advanced": the power range has a
  "Control manually" switch that turns its track into one slider, with the power and the live speed beside it.
- **Starting a calibration ends a fan's manual speed.** The calibration takes the fan over, and afterwards the curve (or
  hardware auto) runs it again. Identifying and coupling keep the manual speed.
- **A new setup assistant: welcome, fans, airflow & profile, done.** It first asks for the kind of computer (tower,
  server, laptop or open bench). Placing a fan is a click into the case diagram, the airflow step shows the pressure
  balance, and any step can be revisited. Laptops get a shorter assistant without a case view or pressure balance.
- **The overview shows four tiles** (status, hottest sensor, average temperature, fans) with the notices below them.
  The average covers the sensors the running profile's curves read. The status tile says what the service is doing.
- **A hot sensor is a notice, no longer critical.** From 80 °C it shows orange; it turns critical only when it stays
  within 5 °C of the over-temperature limit for 30 seconds.
- **Settings in plain, short sentences**, and locked actions say why. Start points show in percent ("starts at 38 %").
- **Import and reset wait for the service's answer** and say whether they were applied, corrected, refused, replaced or failed.
- **Start at login is per user.** The Windows installer no longer offers a machine-wide autostart; switch it on under
  Settings › Program.
- **The window in the tray frees its memory.** With "Keep running in the background when closed", closing the window
  releases its memory about two seconds later (about 40 MB less on Windows 10 with the overview open). Unsaved edits and
  the open area are kept.
- **The app in the tray does less work:** it applies no state and asks the service to stop sending snapshots until a
  window comes back. Manual fan speeds set in the overview end when the window goes to the tray.
- **Built for .NET 10** (LTS) instead of .NET 8, which reached end of support on 10 November 2026. **Smaller downloads
  and installs:** the Linux tarball, `.run` and `.deb` and the Windows installer ship a single .NET runtime for both the app and the
  service (the installer is about 37 MB instead of 61 MB).
- **"Full speed" instead of "Hardware auto"** where LinFan keeps a fan at full speed (a pump without a curve, a fan
  without an automatic mode, a Dell laptop fan sharing its switch). The tooltip says why.
- **A pump that does not turn during calibration** gets its own message, asking to check that the pump runs.
- **Command line and service log are in English.**
- **Settings › Fans shows a fan's warnings in its row** (standstill, failed control, a calibration that no longer fits),
  at the top of Advanced while it is open.

### Fixed

- **Importing a file that is no LinFan backup no longer empties the configuration.** A copy of the service's own
  `config.json`, or any other JSON without a configuration in it, was offered as a backup with no fans, profiles or
  curves, and confirming it replaced everything with that. Such a file is now refused as no valid backup.
- **A fan that no longer follows its setting is noticed at low speeds too.** Near its start point a fan's speed was not
  compared with its calibration at all, so one stuck at full speed went unnoticed there - for some fans most of their
  everyday range. It now counts when the fan turns clearly faster than it did at the end of that range, and the notice
  asks to check the plug as well.
- **The overview's calibration notices** (the new 0 % stop, the fans not calibrated yet) no longer appear while a
  calibration runs, including between the fans of "Calibrate all", and no longer count fans without a speed sensor,
  which no calibration can measure.
- **Long fan names** no longer run over the overview's fan table or the control loops' chips: they are trimmed, and the
  full name shows in the tooltip.
- **The "Advanced" header** opens from anywhere in its row.
- **The bulk position menu shows the current positions each time it opens.** After changing the case type it still
  listed the old case's positions. Likewise the sensors' "Move to" menu kept the groups it first showed, and the airflow
  proposal's profile menu the profiles it first showed - new or renamed ones were missing, and the running profile, or
  a target changed outside the menu, could be marked wrong.
- **Windows: fans on Nuvoton NCT6683D, NCT6686D and NCT6687D boards go to 100 % when LinFan lets go of them.** The
  hardware library does not return them to the board's automatic control, so they stayed at a fixed speed while shown as
  automatic. Winbond W83627, W83667 and W83687 fans were never handed back at all. Fans LinFan never controlled stay on
  the board's automatic control.
- **Windows: USB fan controllers (NZXT Kraken, Razer PWM PC Fan Controller) are no longer set to a fixed speed.** A fan
  LinFan controlled goes to 100 % on every hand-back; one it never controlled is left as the controller has it.
- **Windows: ARCTIC Fan Controllers and AMD Radeon graphics fans are read-only.** The ARCTIC driver can stop the
  controller's other fans with its first write, and the Radeon interface is ignored by current drivers. ARCTIC
  controllers are no longer set to 30 % when LinFan closes.
- **Windows: a read-only run without administrator rights no longer hands fans back on exit,** and a hand-back the
  hardware silently refuses leaves full speed (not at a Windows shutdown or restart, where fans are handed straight to
  the board). Switching a fan to manual starts it at full speed.
- **Windows: fans on hardware auto show their actual power,** not 0 or the last value LinFan wrote.
- **Windows: a CPU temperature LinFan cannot read is no longer taken for 0 °C.** Without a working PawnIO driver the
  library reports the CPU as 0 °C, on some AMD chips even below zero. Such a reading now counts as unreadable.
- **A mainboard temperature input with no sensor no longer trips the fail-safe.** Super-I/O chips report it as -128 or
  127 °C and flip between them. 127 °C counts as over-temperature only together with -128 °C on a mainboard chip.
- **A fan whose writes keep failing** is handed to the firmware after three failed writes and retried a minute later,
  instead of switching every second. **A fan the firmware takes back** (Linux) is back on its curve within 30 seconds.
- **A fan whose curve held it at 0 %** goes to the firmware when the curve's sensor becomes unreadable, instead of staying stopped.
- **Linux, Nuvoton chips:** a handed-back fan returns to the BIOS's own mode instead of "Thermal Cruise", which many boards
  leave at 0 °C targets, making fans run loud.
- **Linux: NZXT Kraken coolers (2023, X53/Z53) are handed back at full speed**; their driver's automatic mode would load
  an empty curve.
- **Linux, Dell laptops (dell_smm):** when LinFan drives one fan, the others run at full speed rather than on their last
  speed; the BIOS takes them back only together.
- **Linux: fans the driver does not let anyone write are shown read-only**, and fans on controllers without a mode switch
  (Corsair Commander Pro, Aqua Computer, ASUS ROG Ryujin, some Dell laptops) can be calibrated and set by hand.
- **Linux: NVMe drives and memory modules keep their names after a reboot**, keyed by PCI address and slot. Existing
  settings move over on the first start.
- **Linux: the service starts on systems without ICU**; before, the fail-safe never ran there.
- **A failing control loop restarts the service** (exit code 1 instead of 0), so systemd and the Windows failure actions
  start it again.
- **Windows: a missing PawnIO driver is named** in the setup assistant, Settings › Diagnostics and the overview, with a
  button to PawnIO's site. LinFan does not install PawnIO yet.
- **Windows: the service waits for a LinFan daemon started by hand** instead of failing and restarting every few seconds,
  and GUI connections can no longer end up at that daemon.
- **Windows installer:** an upgrade right after a crash no longer stops with "could not be stopped", and a failed service
  setup is reported (silent install: exit code 10). A second setup started while one is running now says so and exits
  instead of running alongside it.
- **Windows install script:** an upgrade no longer leaves the service stopped when a file of the old build is still in
  use - it waits up to 10 s, and if the copy fails the previous build is put back and started again. Upgrades keep the
  plausibility trace (`logs\plausibility.log`) instead of deleting it.
- **Calibration no longer stores a wrong start point.** A PWM that the fan holds only while turning is not stored, and
  the start point is found to about 3 % rather than a whole 12.5 % ramp step. A start boost is no longer stored as speed.
- **Calibration waits until a fan really stands** and a fan that is still coasting down is no longer taken for one that
  holds its speed. A calibration takes up to about a minute longer.
- **Calibration measures full speed** (the ramp ended at 87 %), and fans that run fast at 0 % are calibrated, coupled
  and identified correctly. Recalibrate such a fan once.
- **Calibration discards a measurement whose speed does not follow the PWM**, and a fan that never turned fails with
  "did not turn at any step". An unplugged fan no longer replaces its stored calibration.
- **Impossible speeds** (above three times the calibrated maximum or 20,000 RPM) count as no reading, in the plausibility
  check, in calibration and for pumps.
- **Automatic speed-sensor coupling and the standstill warning are more precise:** a coasting fan is not misread, an
  unreadable sensor is not counted as 0, and a fan that stands still is reported about a minute after it should turn.
- **Calibration and coupling** report "Another fan action is still running" at once instead of timing out.
- **A calibration started right after another one finished** is no longer cancelled a second later.
- **Overview and settings:** the manual slider is locked while a fan is calibrated, identified or coupled; the setup
  assistant's "Calibrate" is enabled without first moving a fan's switch; saving keeps a curve source that is not detected
  right now.
- **Command line exit codes:** `calibrate` exits with 4 when it discards a measurement and with 3 when cancelled or when
  the temperature is lost; `auto` on a fan without hardware auto sets full speed and exits with 0 instead of 1.
- **Settings survive an unreadable `ui.json`:** window size and dismissed hints are kept.
- **A double click on the tray icon** no longer opens two windows.

### Compatibility

- **Recalibrate your fans after updating.** Fans calibrated by an older version show "Recalibrate", and the overview
  suggests it: their calibrations can hold start points or speeds that the fixes above correct. Fans that run fast at
  0 % need one recalibration.
- **Windows NCT6683D/6686D/6687D and Winbond W83627/W83667/W83687 boards: restart the PC after updating LinFan.**
- **Windows: the service runs from the `App` folder.** An upgrade removes the old `Daemon` folder and updates the
  service's program path. A first install asks for a restart; unattended installs need `/NORESTART`.
- **Command line output is in English.** Scripts that parse the German output need adjusting.
- **Older services** read the "Motherboard" position as no position (set it again after updating both), and do not know
  the tray pause: the service then logs a warning ("IPC-Kommando ignoriert") each time the window goes to the tray.
- **An app up to 0.5.0** shows a calibration the service refused as busy, or discarded as not following the PWM, as an unknown error.
- **Windows:** curves on AMD Radeon and ARCTIC fans no longer apply; the driver or the controller keeps them.
- **macOS 14 and Linux with a glibc older than 2.27** are no longer supported. .NET 10 runs on macOS 15 and later and on
  Linux with glibc 2.27 or later.
- **App and service of different versions** read "Controlled by LinFan" differently - both safely. The app names a
  service that runs another version.

## [0.5.0] - 2026-11-13

A new overview that shows what needs attention, an app that notices replaced hardware - and a security review of
everything between the app, the service and the fans.

### Added

- **A new overview.** Four tiles - status, hottest sensor, fan average, running profile - and a status that lists
  what needs attention, each notice with the action that resolves it. Below follow one row per control loop (its
  input with a history, a mini curve, the fans it drives, an on/off switch), the temperatures per sensor group and a
  fan table whose "Controlled by" shows what the service really did. Without a connection the overview keeps the
  last state, dimmed, and locks every control.
- **Replaced hardware is noticed.** The service remembers the device behind each fan and sensor - a graphics card,
  drive or Wi-Fi card by its PCI ids or model, on Windows by its hardware name. When another one turns up under the
  same entries, a dialog offers to keep the settings, recalibrate or set it up as new; until then its fans run as
  before. Entries of hardware that is gone can be removed there too.
- **Fans are checked against their calibration.** A fan that stays clearly slower or faster than calibrated for a
  minute, or stands although it should turn, gets a notice to recalibrate - on the overview and at the fan in the
  settings, next to its recalibrate button. It is the only way a case fan swapped on the same header shows up. Backups
  keep the calibration's measurements.
- **Two more themes and an accent colour of your own.** Terminal (green on black in the system's terminal font) and
  High contrast (all text at 7:1, framed controls, a strong focus ring); the accent comes from six presets or a hex
  value and is adjusted per theme to stay readable. Temperature colours follow the theme.
- **Undo and redo for every edit** (Ctrl+Z, Ctrl+Y). Live actions - switching the profile, a curve's on/off switch,
  a calibrated start point - stay out of it.
- **Case types: tower, server / rack, laptop and open bench**, each with its own diagram and positions; laptop and
  open bench have no pressure balance. Intake and exhaust may share a side of the case.
- **Sensor groups in Settings → Sensors**: rename, reorder, merge and delete them, or group the sensors
  automatically by driver; several sensors move at once or by drag and drop.
- **Curve templates and a better chart.** The fans' power limits and the hysteresis band are shaded; a double-click
  adds a point, Delete removes it, the arrow keys move it.
- **Banners that say what is wrong**: the service is unreachable (with the command to check it), access is denied
  (group membership), the service lacks the rights to write fan speeds, or it sends data this app cannot read.
- **Reasons instead of guesses.** The app and `LinFan.Daemon list` name why a fan is read-only - missing rights, a
  driver lock (a ThinkPad without `fan_control=1`, with the fix) or no control interface - and the overview says
  when the service could not use the saved configuration, and where it moved an unusable one.
- **An error log for the app.** An unexpected error no longer closes it; it goes to `gui.log`, and a notice shows
  where.
- **The version under the settings menu**, with a GitHub link and a note when the service runs another version.
- **Fans can be named in the setup assistant** - unnamed ones are "Fan 1", "Fan 2" … everywhere - and a sensor gets
  its hardware name back with one click.

### Changed

- **A reworked layout.** A header with the profile button and a gear for the settings, unsaved changes in a floating
  bar (undo, redo, discard, apply, Ctrl+S), profiles and curves in one tree, fans sorted by mounting position, and
  the airflow page built around a diagram of the case.
- **Profiles switch from the header, unsaved changes or not** - "Apply & switch", or "Discard & switch", which Ctrl+Z
  takes back.
- **A fan's settings in three blocks.** Min and max share one slider that stops at the calibrated start point,
  calibration and speed sensor show their state before their actions, and the manual test shows the live speed.
- **The airflow proposal goes into a profile you pick**, or a copy of it, and lists only what would change.
- **One speed sensor, one fan - kept by the service too.** A fan whose sensor another fan is coupled to shows no
  speed and cannot be calibrated until it has its own, instead of measuring the other fan.
- **The service sends its configuration only when it changed**, not with every update.

### Fixed

- **Closing the console window hands the fans back (Windows).** Closing the window of a hand-started daemon or of
  `set`/`calibrate` with the X ended the process before the fans were returned: a fan stayed on its manual value, and
  the next run counted as untrusted until a restart. The process now waits for the hand-back first.
- **Calibration waits for a fan to stop.** A fan still running down read as turning at 0 % and got a start point of
  0 %, where its curve could hold it standing still. A fan whose start point shows 0 % is worth calibrating again.
- **Fans end up where they belong.** After identify, coupling or a failed calibration they return to their curve
  instead of staying on hardware control. A fan let go by hand, by a curve without a readable sensor or by a write
  that failed part-way goes back to hardware control instead of keeping its last speed - possibly 0; channels without
  an automatic mode go to full speed.
- **A fan's maximum can no longer be set below its start point**, where every curve value would have stopped it.
- **Manual control starts at the fan's current power** instead of dropping to 0 % first, and its switch follows when
  the service lets go.
- **A speed the hardware refuses is no longer shown as applied**, and a control mode that cannot be read shows as
  unknown instead of automatic.
- **Profiles and edits behave.** Applying and switching in quick succession no longer cancel each other out, the app
  never claims a profile the service did not switch to, opening a profile shows no phantom changes, the airflow
  proposal no longer mixes up profiles, and a calibrated start point is no longer lost to a save made at the same
  moment.
- **Sensor names follow the hardware.** Hardware labels were saved as own names, so a replaced graphics card kept the
  old model's name; "Use the hardware name" repairs such a name.
- **The CPU curve no longer reads too low.** Cooler sensors in the CPU group (a Ryzen SoC, the mainboard's "CPUTIN")
  and Intel's "Distance to TjMax" no longer pull the CPU temperature down.
- **Linux: a curve stays with its fan when the kernel renumbers identical sensor chips.**
- **The command line leaves a running daemon alone.** `set`, `calibrate` and `init` refuse while one runs (exit code
  3), and `list` or `monitor` as root no longer hand its fans back on exit. `set`, `calibrate` and a daemon started by
  hand return the fans when their terminal closes.
- **Importing a backup asks first**, and reports success only once the service took it.
- **Actions the service would refuse are not offered.** Calibrate, identify, couple and the manual test are locked,
  with the reason, in a dry run, while offline or during another device action - and calibrate also for a fan without
  a speed sensor to measure with, until one is coupled.
- **Smaller fixes:** readable checks and switches in the dark theme, readable tooltips on accent and red buttons, theme
  tiles aligned left with as many per row as fit, the curve editor follows a language switch, no `systemctl` hint on
  macOS, clearer service log messages.

### Security

- **The over-temperature protection cannot be stalled.** A client that stops reading, a configuration that keeps
  failing to apply or a hot sensor that stops reporting no longer keep it from acting, and a failing control step
  hands the fans back to the hardware.
- **Input from the app connection is bounded and checked** - sizes, ranges, ids, control characters - so it can no
  longer slow the control loop, forge log entries or leave a configuration that keeps the daemon from starting. An
  unusable configuration file is set aside as `config.json.invalid…` and the fans stay on hardware control; a reset
  keeps the over-temperature limit.
- **Other local accounts can no longer block fan and temperature access** with file locks.
- **Stopping always hands the fans back.** The restore runs right at the stop request and, on Linux, at every start;
  systemd restarts a hung daemon and runs `restore` after every stop, a crash included.
- **Only one daemon drives the fans.** A second one finds the running daemon, exits with code 3 and touches nothing -
  on Windows too.
- **The systemd service runs in a sandbox** (exposure 9.4 → 3.0): no network, no home folders, only the hwmon files
  and its own paths. The framework-dependent unit therefore needs the .NET runtime outside `/home` and `/root`.
- **Least privilege and an audit trail.** A daemon without root touches no fan, the app connection takes at most 16
  clients, configuration and log are owner-only on Linux, and the log names the account and process behind every
  change.
- **App hardening.** Messages from the service are capped at 16 MiB, the update notice only opens LinFan's release
  page, and the single-window check no longer falls back to the shared temporary folder.
- **Windows: no slow fans after a crash.** After a crashed LinFan process, or next to one still writing, fans without
  a curve run at full speed until the next reboot instead of at the speed it left behind.
- **Windows: locked-down service access.** Without the "LinFan Users" group nobody but administrators gets in, the app
  only talks to a service run by the system or the administrators, and no other account can reach your LinFan window.
- **Windows: locked-down data folder and install source.** Installing or upgrading makes `%ProgramData%\linfan`
  read-only for users and removes what LinFan did not write there; the install script only installs the build that
  came with it.

## [0.4.0] - 2026-08-15

The fans stop chasing every temperature spike - and a profile can be built before it takes over.

### Added

- **Curve smoothing.** Each curve averages its temperature over a short window - 3 seconds by default,
  adjustable per curve, `0` switches it off - before it is applied. Some processors, AMD's in particular,
  report brief and very steep spikes the moment load arrives, and the fans would surge and drop back
  within seconds; hysteresis could not absorb that, because it filters how *far* the temperature moves,
  not how *briefly*. Sustained load still arrives in full, only a little later, and the over-temperature
  protection keeps reacting to the raw reading, immediately.
- **Settings → Airflow shows what is already in effect.** The section used to open blank, so a machine
  that had been tuned looked exactly like one that never had been. It now lists the fans following an
  airflow role curve - each with its mounting position and curve - above the pressure balance of their
  positions, for the profile you have open.

### Changed

- **A profile can be prepared before it takes over the fans.** Picking a profile used to hand the fans to
  it on the spot, so there was no way to build another setup without the machine following along. The
  side menu now lists profiles the way it lists curves: selecting one opens it, a green dot marks the one
  actually regulating, and only its "Active" switch hands the fans over - once pending changes are
  applied, since the service would otherwise take over its own saved copy rather than what is on screen.
  The overview therefore always shows what the service is really running.
- **Profiles and unsaved changes moved into the window header.** Both tabs lost the bar above their
  content and gained its height: curves and profiles are managed in the curves tab's side menu, each list
  with a plus in its heading, while the running profile and the buttons to apply or discard pending
  changes sit in the header, in reach from every tab. A blocked "Active" switch now names its reason
  instead of sitting greyed out without a word.
- **The interface tells things apart by more than text.** The three tabs and the curve editor's sensor and
  fan lists carry symbols; message cards show a severity icon beside a wider stripe and switch both when
  their severity changes; a screen's confirming action is filled in the accent colour and destructive ones
  in red, so colour keeps meaning something; and an active curve's temperature is coloured on the same
  scale as the readings below it - amber from 60 °C, red from 80 °C.
- **Sections slide open instead of jumping.** Active curves, temperatures, fans, a curve's data points and
  a fan's advanced settings expand and close in a short animation, the header arrow folding over in the
  same motion - and no longer clipped by the header row on the way.

### Fixed

- **Dialogs get the dark title bar too.** A confirmation or setup window kept the light system title bar
  for as long as it was open, while the main window had the right one.
- **Installing over a running LinFan works on Windows.** The install and uninstall scripts closed the
  service but not the app, so an upgrade stopped with "the process cannot access the file
  Avalonia.Base.dll" and an uninstall silently left files behind. Both now close a running app from the
  install directory first; one started from a source tree is left alone. The one-click installer was
  never affected, and the Linux uninstall script gained the same step.

## [0.3.1] - 2026-08-13

One window again - no matter how often you start LinFan.

### Fixed

- **LinFan opens only once.** Every launch used to start a GUI of its own: several windows on the same
  daemon, each with its own tray icon, each saving settings and window geometry independently. A further
  launch - desktop icon, start menu, autostart - now hands over to the instance that is already running
  and brings its window to the front, out of the tray as well, instead of adding another one.
- **Repository only:** line endings are now fixed to LF on every platform. A Windows checkout used to
  hand out CRLF while the project's own formatter writes LF, so running it left Git reporting hundreds
  of changed files that did not differ by a single byte. Nothing about the application changes.

## [0.3.0] - 2026-08-12

LinFan gets its own look - and the setup assistant no longer loses fans along the way.

### Added

- **LinFan logo and app icons**: the wordmark in the GUI header and on the assistant's welcome page,
  plus a proper icon for the window and tray, for the executable in Explorer and the Start menu on
  Windows, and for the application menu and dock on Linux (it used to borrow a generic system icon).
  The installers and the `.deb` ship it.
- **Windows: the native title bar follows the app theme** - no more light system bar above a dark window.

### Fixed

- **The setup assistant no longer loses the fan after a skipped one.** A coupling request that arrived
  right after the previous run was silently discarded, so the GUI waited out its timeout and wrote the
  fan off - skipping both its speed-sensor coupling and its calibration. Requests now wait out the cool
  down instead of vanishing.
- **Inert fans are no longer reported as having no tachometer.** The reference measurement waits longer
  for the fan to coast down - coasting down takes far longer than spinning up, and a large CPU cooler
  was still near full speed when measured. The log now also records what was measured, so a fan that
  genuinely has no tachometer can be told apart from one that was measured too early.
- **The speed-sensor coupling refuses to start when it is already hot.** It parks every fan near zero
  for the measurement, so it now requires headroom below the fail-safe limit rather than starting just
  under it.
- **No more raw hardware paths as fan names.** Entries created by a calibration or a coupling kept the
  device path (`/lpc/nct6797d/0/control/1`) as their display name. They now show the hardware label
  until you pick a name of your own, and the calibration message names the fan instead of its id.
- **Restoring a backup no longer drops the speed-sensor assignments.** The GUI never put them on the
  wire, so a restore reset every fan to "no sensor" even though the backup file held them - and every
  coupling you had run was lost with it. The calibration was already carried; both travel together now.
- **The English interface was partly German**: the theme picker ("Hell"/"Dunkel") and the point and
  sensor counts in the curve editor and dashboard now follow the display language and switch with it.
- **Setup assistant, calibration step**: the content scrolls, so the progress card no longer pushes over
  the buttons while a fan is being coupled or calibrated.

### Changed

- The device lists' filter reads **"Hide here too"** instead of "Hide hidden" - it hides entries you
  already marked hidden from *this* list as well.

## [0.2.0] - 2026-08-04

Curve and UI refinements - step interpolation, visibly smoother splines, toast notifications,
and a sharper airflow analysis.

### Added

- **Step interpolation** for fan curves: the points act as thresholds - the level holds until the
  next point is reached (classic BIOS-style control, avoids constant small adjustments).

### Removed

- **Free-form fan groups**: fans now group solely by their installed position (the manual group
  field was a redundant override). Existing fan group names in the config are ignored on load and
  dropped on the next save. Sensor groups are unaffected.

### Changed

- **Spline interpolation now visibly smooths**: the engine no longer clamps the spline to the
  straight connection between points, which had made it indistinguishable from linear on typical
  fan curves. Monotonicity and no-overshoot guarantees remain.
- **Airflow analysis**: hidden fans and sensors are excluded entirely (no suggestion, no pressure
  weight, no curve source). CPU/GPU curves now average *all* sensors of their component (matched
  by name or group) instead of tracking a single one - more representative on AMD CPUs whose
  Tctl/Tdie read far above the SoC sensor.
- **Default curves reach full speed earlier**: suggested and onboarding curves hit 100 % at
  82-86 °C, comfortably below the fail-safe threshold (90 °C), so fans ramp up smoothly before the
  watchdog would take over.
- Curve editor: the mix, interpolation, and hysteresis inputs are right-aligned.
- **Notifications are toasts now**: the header banners (unsaved changes, daemon unreachable,
  calibration progress, update available) and the inline status lines (save result, backup/import)
  moved into a toast overlay at the top right - showing one no longer shifts the page. Every toast
  has a close button; success messages fade out on their own, errors stay until dismissed.

### Fixed

- A latent spline bug that let non-monotonic curves dip below the lowest drawn point (stale
  tangent values in the Fritsch-Carlson limiter).
- Group suggestions: clicking a suggestion in the sensor group field now applies that suggestion
  instead of creating a new group from the typed prefix.
- Group names that differ only in casing ("cpu" vs. "CPU") now land in one block on the dashboard
  and in the curve editor.
- Inputs release keyboard focus when clicking elsewhere in the window; pending edits in the group
  field are committed by the click-away.
- The "Ungrouped" fallback label on the dashboard and in the curve editor is localized now (it was
  hardcoded German).

## [0.1.0] - 2026-08-03

First public release - fan control for **Linux** (primary focus) and **Windows**,
**macOS** best-effort. License: GPL-3.0-or-later.

### Added

- **Daemon + GUI, cleanly separated**: a privileged daemon (systemd / Windows service) drives
  the fans along temperature curves (interpolation, hysteresis, clamping); the Avalonia GUI runs
  without root and talks to it over local IPC (Unix socket / named pipe).
- **Fail-safe built in**: on over-temperature, errors, or shutdown a watchdog ramps the fans to
  full speed or hands them back to the hardware's automatic control.
- **Onboarding with calibration**: per fan, the PWM→RPM curve and the spin-up point are measured;
  an automatic tachometer coupling empirically pairs each fan with its RPM sensor.
- **GUI**: live dashboard (temperatures, fan speeds), curve editor with profiles, case view with
  fan positions, tray mode, configuration backup/restore, interface in English and German.
- **Hardware backends**: Linux `sysfs`/hwmon, Windows LibreHardwareMonitor, macOS IOKit/SMC
  (validated on Apple Silicon; reading without root, control as root - service integration to
  follow).
- **Update notice**: the GUI reports newer GitHub releases (notice only, no auto-download, can be
  disabled).
- **Packages**: Linux tarball plus `.deb`/`.run` installers, Windows ZIP and a one-click
  installer (`.exe`).
