# Windows live checks

Scripts for the release checks that need real hardware: a Windows PC with LinFan installed, real fans, the real
service. Start one command, leave the PC alone, then hand over the result folder. Everything the tests can cover
(`dotnet test`, the GUI simulator) is left out. This folder covers only what the firmware and Windows do.

Windows PowerShell 5.1, elevated. Nothing here is installed. The scripts run from this folder.

## Run

Open PowerShell as administrator in the repository root (or copy this folder to the test PC), then:

| Variant | Command | Takes | You do |
|---|---|---|---|
| Health + hand-back | `powershell -NoProfile -ExecutionPolicy Bypass -File tools\live-checks\windows\Invoke-LiveChecks.ps1` | ~3 min | nothing |
| + post-reset, restart | `... Invoke-LiveChecks.ps1 -Reboot Restart` | ~8 min | quit the LinFan GUI (tray too) and save your work first: the restart is forced |
| + post-reset, full shutdown | `... Invoke-LiveChecks.ps1 -Reboot Shutdown` | ~8 min + you | the same, then power the PC on again after it switched off (keep it plugged in) |
| Emergency restore | `... Invoke-LiveChecks.ps1 -Phase Restore` | ~1 min | - |

Results: `C:\Users\Public\linfan-live-checks\<yyyyMMdd-HHmmss>\` and `<yyyyMMdd-HHmmss>.zip` next to it. With a reboot,
the folder is finished by a scheduled task after the boot, about 4-5 minutes after Windows starts. Wait for the
zip before you hand anything over; if there is none about 10 minutes after the logon, run `-Phase Restore`. An after-boot
phase that failed before it could add to the results leaves its error in `afterboot-error.txt` in
`C:\ProgramData\linfan-live-checks` (and in the run folder when it can write there). The run folders are writable only by administrators and SYSTEM and readable by
everyone.

Options: `-StoppedSec <30-600>` is how long the service stays stopped in the hand-back (default 60 s; the BIOS curve
needs ~45 s to settle on some boards). `-OutRoot <folder>` puts the results somewhere else.

## What each check proves

Check ids are prefixes. A check may appear more than once, for example once per fan or once per service start.

### Service health (`health.*`, again as `afterboot.health.*` after a reboot)

- `version`: service and GUI binaries are the same build.
- `service.running`, `service.start-type`, `service.failure-actions`: the service runs, starts automatically and
  restarts 3 s after a crash (3x, counter reset after 60 s, failure flag on). This is what the installer sets. The values
  are read from the registry, because `sc.exe` output is localized.
- `log.*`, from the service log since its last start:
  - `log.start` and `log.running`: the start line and `ControlLoop running` are there.
  - `log.errors`: no `ERR`/`CRT` lines.
  - `log.known-bad`: none of these patterns appear: untrusted restore, PawnIO missing, GPU-only, fail-safe, hang
    watchdog, failed restore, IPC client dropped, hardware gate blocked.
  - `log.warnings`: `MANUAL` when there are `WRN` lines, with the lines as evidence. Some are normal (calibration
    notes), so read them.
- `markers`: exactly one `lhm-restore.*.marker` of this boot (by its content, the BootId), the running service's own.
  No other process wrote fans in this boot. Markers of earlier boots do not affect trust and are listed as
  `markers.old-boot` (`INFO`): the service deletes them only when it meets no marker of this boot first, so a killed
  process's marker can outlive one boot. After a post-reset boot without a `PASS`, `afterboot.health.markers` also
  expects the planted `lhm-restore.0.0.marker`, and the untrusted warning in `afterboot.health.log.*` is expected
  (`log.untrusted`, `INFO`).
- `scm.crashes`: unexpected service ends (7031/7034) this boot, as information.
- `ipc.snapshot`: a client gets a snapshot over `\\.\pipe\linfan`. The daemon is `Active`, not in dry run or
  fail-safe, and reports the installed version. `ipc.fans` lists every fan as the service sees it.

### Hand-back (`handback.*`)

The read-only CLI `monitor` records every speed sensor once a second while the service is stopped for `-StoppedSec`
seconds and started again.

- `stop.restore`: `Stop-Service` hands every fan back. The log has the stop line (`ControlLoop stopped - fail-safe
  RestoreDefaults done`) and no restore problem (`ERR`/`CRT`, `RestoreDefaults failed`). A clean restore logs no line of
  its own: the backend's result is logged only when it changes.
- `stop.marker`: no restore marker is left after the stop. The clean (trusted) path was taken.
- `restart`, `restart.log.*`: the service serves again, and its new start log is clean.
- `baseline`: each sensor's RPM on the BIOS curve at the end of the stopped phase, read twice with `list`. The
  post-reset check compares against it.
- `trace.<sensor>`: `INFO` only. Speed while running, the peak after the stop, the settled speed and when it settled.
  `handback-rpm.csv` holds the whole trace, `;`-separated with a decimal point on every machine.

### Post-reset (`postreset.*`): does POST reset the fan registers?

This check decides whether the service may skip the hand-back at OS shutdown. If it does, it must rely on the
BIOS resetting the fan registers on the next boot.

Before you start: quit the LinFan GUI completely (window and tray icon), save your work, and let pending Windows updates
reboot first. The run refuses while Windows waits for a reboot (CBS `RebootPending` or Windows Update
`RebootRequired`), at the start and again right before the kill. File renames queued for the next boot
(`PendingFileRenameOperations`) are common and only recorded (`run.pending-renames`, `INFO`); the evidence points out
any that touch LinFan or PawnIO.

1. Preconditions. Post-reset runs only when `health.markers`, `health.ipc.snapshot`, `handback.stop.restore` and
   `handback.restart` passed in this run, no LinFan GUI process runs, the service runs with the installer's settings
   and the hand-back gave a baseline. Otherwise the verdict is `MANUAL` and no fan is touched.
2. It picks candidates. A candidate is a mainboard fan (a Super-I/O channel, id `/lpc/...`) that is controllable, has a
   speed sensor and a baseline, and is not a pump (`isPump`, a pump the snapshot reports, or a pump-like name), hidden,
   busy or manual already. Each is held at ~90 % only (raw 230; `maxPwm` limits curves, not a manual value), never low.
   Fans whose calibration predicts a clear gap to the BIOS baseline (at least 300 RPM and 30 %) come first.
3. It registers a one-shot SYSTEM task (`\LinFan\LinFan live checks - after boot`). The task runs a protected copy of
   these scripts in `C:\ProgramData\linfan-live-checks\runner\` and has three triggers: at startup, at logon (the startup
   trigger may not fire after a Fast Startup boot) and once 10 minutes after registration (a dead-man switch, which
   also runs after the boot if the PC was off at that time).
4. On a connection that it reads without pause until the kill, it checks that the pipe is served by the service process
   and holds the first candidate with `setManualPwm`, as the GUI would. A client that stops reading loses the hold. A
   hold is rejected, released and confirmed released before the next candidate (3 at most) when the fan is not held,
   does not settle, turns slower than half its calibrated speed (at least 200 RPM: stalled, or not a fan), or is not
   clearly away from its baseline. Without a clear gap there is no reboot (`MANUAL`).
5. It sets every other fan the service drives to full speed: controllable, not a pump, not hidden, and not on firmware
   auto (`HardwareAuto`) or at full speed already. The snapshot's PWM is the value LHM last wrote, not a register
   read, so it confirms within 25 s that each is manual at PWM 250 or more and, if it has a speed sensor, turns at 80 %
   of its calibrated maximum or, without a calibration, clearly above its BIOS-curve speed (`full-speed`). Otherwise it
   stops before the kill.
6. Right before the kill it checks that Windows still waits for no reboot, sets the service to manual start without
   failure actions (read back from the registry) and takes a last look at two fresh snapshots in a row. It refuses
   when the service is in fail-safe or runs a device action, the hold or a full-speed fan ended, the hottest sensor is
   less than 20 C below the fail-safe limit, the service or pipe server process changed, the LinFan GUI started, the
   after-boot task is gone, `state.json` is missing or done, or less than 5 minutes are left before the dead-man
   trigger.
7. It kills the service process. This is how Windows ends a process at shutdown: no hand-back. Then it checks:
   - the service stays stopped (`kill`);
   - the fan keeps the held speed (`held-after-kill`, with the hottest sensor as information).
8. It restarts the PC, or shuts it down fully (`shutdown /s /f /t 0`). Without `/hybrid` this is S5 even with Fast
   Startup on.
9. After the boot, before LinFan starts, the task:
   1. Checks that the BootId advanced (`boot-id`) and records the boot type (Kernel-Boot 27: `0x0` cold, `0x1` Fast
      Startup).
   2. Reads the fan speeds 6 times with `list`, ~5 s apart (a failed read is retried until 120 s are up). It writes
      the verdict from the median of the last 3 reads (`verdict`). The full-speed fans that witness the reset are read
      too (`full-speed-after-boot`).
   3. Puts the service back, in this order and each step on its own: the installer's settings (`restore`), a restore
      marker of this boot when the verdict is not `PASS` (`untrusted-marker`), the service start (`service-running`).
      Only then it logs.
   4. Checks the new start (`start`) and the untrusted warning (`untrusted`): expected exactly when the marker was
      planted. Without a marker the killed process's own marker belongs to the old boot.
   5. Runs the health checks again, deletes itself when the service runs with the installer's settings, and writes
      the summary and the zip.

`postreset.verdict` can be:

- **PASS**: after the boot the held fan is clearly away from the held speed and nearer its BIOS baseline. POST reset the
  register. A warm CPU right after the boot can lift a CPU fan's BIOS curve. So the held fan also passes when it is
  strictly between the two speeds, has moved at least 40 % of the way back, and at least two witnesses are back at
  their BIOS speed.
- **FAIL**: the held fan is still at about the held speed, or a witness is still at full speed. POST did not reset
  every register.
- **MANUAL**: anything in between, or no reading. Other causes: no new boot, the service was already running, the
  fan left the held speed right after the kill (the firmware took it back by itself), or the reboot never happened.
  It is also MANUAL when post-reset was requested but could not run: preconditions failed, the GUI runs, or no fan
  could be held with a clear gap. This check gates a decision, so a quiet skip must not read as a pass.
- **SKIP**: post-reset not requested.

A witness is a full-speed fan that meets all of these:
- It is on the held fan's Super-I/O chip. What POST does to another chip, a GPU or a USB hub proves nothing here.
- It has its own speed sensor, and its baseline is that of a running fan (at least 100 RPM).
- It was at full speed after the kill, clearly away from its baseline (the same gap as for a hold). A fan whose BIOS
  curve already runs it near full speed cannot tell a reset apart from a frozen register.

A witness with fewer than 2 reads, one that reads under 100 RPM (no signal), or one between its two speeds cannot be
judged. Then the run is not PASS.

#### Fail-safe

- From the hold until the reboot, every fan LinFan wrote stays at its last value with no watchdog: the held fan at
  ~90 %, every other fan the service drives at full speed. Pumps keep the value the service's pump guard gave them;
  hidden fans and fans on firmware auto stay on firmware auto.
- Every path back puts the service back in the same order: settings, marker when due, start; logging comes after.
  The script's own `finally` covers an error, Ctrl+C and a reboot that does not come within 180 s. Closing the console
  window, or Ctrl+C during the 180 s wait, ends the script without that; then the dead-man trigger runs the after-boot
  phase within 10 minutes, finds no new boot, and puts the service back. Still, leave the window alone. The script
  holds the lock `Global\LinFanLiveChecks` from the task registration to the end of its own recovery; the after-boot
  phase waits up to 3 minutes for it, so a dead-man run never restores next to the script's recovery
  (`afterboot.lock` when it had to go ahead without it).
- The task stays registered and retries at the next start or logon (`task-kept`) until the service runs with the
  installer's settings. If there is no zip about 10 minutes after the logon, run `-Phase Restore`: it does the same
  steps, removes the task once the service is back, and finishes the unfinished run with a summary and zip.
- Worst case, if POST does not reset the registers: the fans keep LinFan's values from the kill through the shutdown
  and POST until the task starts the service, about 4-5 minutes after Windows starts.
- Without a `PASS` after a kill, the service starts untrusted: the planted marker (`lhm-restore.0.0.marker`) tells it
  that the saved defaults may be the frozen values. Until the PC restarts (not a Fast Startup shutdown), every
  hand-back in that boot ends at 100 % instead of the BIOS curve, and later health runs in that boot fail
  `health.markers` and `health.log.known-bad`. That is expected.
- After a `FAIL` (or a `MANUAL` that may hide one), the firmware may not take the fans back by a restart at all
  (`firmware-auto`). If the fans do not follow the BIOS curve after the next restart, shut down, unplug the PC (or switch
  the PSU off) for about 30 seconds, then start it: that removes the standby power that keeps the Super-I/O alive.
- A second post-reset run refuses to start while an earlier one is unfinished.

## What a human still does

- After `-Reboot Shutdown`: power the PC on. Unplugging the power cord is a different test: it cuts the standby power
  that keeps the Super-I/O alive, and this script does not cover it.
- Physically unplugging fans (start-point read-back, silent-stop restart, failed restart), pumps, the hang watchdog
  and the installer checks are not covered. See the class 4 table in the `linfan-live-checks` skill and
  `docs/WINDOWS-VALIDATION.md`.
- Read the `log.warnings` lines and the `handback.trace.*` numbers when something looks off.

## Evaluating `summary.json` (for an agent)

```json
{
  "tool": "linfan-live-checks-windows", "schema": 1,
  "computer": "...", "variant": "None|Restart|Shutdown|post-reset Restart|post-reset Shutdown|post-reset ... (ended by -Phase Restore)",
  "startedAt": "...", "finishedAt": "...", "daemonVersion": "...", "guiVersion": "...",
  "overall": "PASS|FAIL|MANUAL",
  "postReset": "PASS|FAIL|MANUAL|SKIP|NOT RUN",
  "checks": [ { "id": "health.log.errors", "status": "PASS|FAIL|SKIP|MANUAL|INFO", "title": "...", "evidence": "...", "at": "..." } ]
}
```

- `overall` is `FAIL` if any check is `FAIL`, otherwise `MANUAL` if any check is `MANUAL`, otherwise `PASS`. `SKIP`
  and `INFO` do not count.
- `postReset` is the status of the last `postreset.verdict` check, the design gate. With `-Reboot` the run is complete
  only when `variant` starts with `post-reset` (written by the after-boot phase or `-Phase Restore`) and `postReset` is not `NOT RUN`.
- For every `FAIL` and `MANUAL`, read `evidence` and then the files next to the summary:
  - `transcript-*.txt`: the console of each phase.
  - `results.json`: the checks as they were added.
  - `state.json`: post-reset state, including the held fan, its baseline and held RPM.
  - `handback-*.txt` and `postreset-list-*.txt`: raw `list` and `monitor` output.
  - `diagnosis/`: `config.json`, `linfan.log(.1)`, `plausibility.log`, `gui.log`, `list.txt`, the service settings,
    the markers, the boot id and the SCM events.
- `INFO` checks carry the numbers a human would look at: the hand-back trace per sensor, the hold attempts and the
  boot type. Compare `handback.trace.*` with earlier runs of the same machine. A changed peak or settle
  time after a LinFan change to the hand-back path is a finding even though it is not a `FAIL`.
