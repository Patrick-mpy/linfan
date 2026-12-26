# LinFan - Architecture (detail)

Complements [README.md](../README.md) with the binding architecture details.

---

**MVC** with process separation: the **model** (domain + hardware access) lives authoritatively in the
**privileged daemon**, **view + controller** run in the unprivileged user process, and the **IPC boundary
is the Controller↔Model boundary**.

```
        GUI process (user, no root)                   Daemon process (privileged)
   ┌───────────────────────────────────────┐      ┌──────────────────────────────────┐
   │   VIEW                CONTROLLER       │ IPC  │   MODEL (authoritative)          │
   │   Avalonia .axaml ◄─► presentation     │◄────►│   domain + services + hardware   │
   │   (DataContext)       logic / commands │      │   curve engine, calibration,     │
   │                                        │      │   fail-safe watchdog             │
   └───────────────────────────────────────┘      └──────────────────────────────────┘
```

## 1. Layers & responsibilities

### Model - `LinFan.Core` + `LinFan.Hardware.*`

Platform-neutral domain in **`LinFan.Core`**:

- **Models/** - immutable records without dependencies: the persisted `AppConfig` (`SensorConfig`, `FanConfig`,
  `CurveConfig`, `Profile`, `FanCalibration`) and the runtime `SensorDescriptor`/`FanDescriptor`.
- **Services/** - the actual logic:
  - `CurveEngine` - temperature → percent/PWM (linear, spline or step interpolation, clamped to 0-100 %).
  - `CalibrationService` - the onboarding flow (ramp PWM, measure RPM, start-up point).
  - `JsonConfigStore` (behind `IConfigStore`) - JSON persistence (load/save, schema versioning).
  - `ControlLoop` - poll cycle: read sensors → smooth, apply curves with hysteresis → set PWM.
- **Abstractions/** - `ISensorBackend` (read), `IFanController` (control), `IConfigStore`.

**`LinFan.Hardware.{Linux,Windows,Mac}`** implement these abstractions per platform (see §6).

Rules:
- Knows **nothing** about Avalonia, IPC, or the GUI.
- No `#if <OS>` switches - platform differences live in `Hardware.*`.
- Lives **authoritatively in the daemon process**.

### View - `LinFan.App/Views`

- Avalonia `.axaml` + **minimal** code-behind (only pure UI concerns like focus, animations).
- Only presentation, layout, bindings. **No** domain/hardware logic.
- The `DataContext` is the corresponding controller.
- Plus the main window's lifetime (`MainWindowHost`): it builds the window, frees it once it closed into the tray and
  asks for the app's end. It knows views and the controller, so it can live neither in `Controllers/` nor in `Services/`.

### Controller - `LinFan.App/Controllers`

- Presentation logic: takes view commands, calls the model via the **IPC client**, holds the bound
  state (live RPM, temperatures, status, calibration progress).
- Mechanics via CommunityToolkit.Mvvm (`[ObservableProperty]`, `[RelayCommand]`), conceptually an
  **MVC controller**. Naming: `XyzController`.
- Marshals incoming IPC updates onto the UI thread (`Dispatcher.UIThread`).
- Contains **no** hardware logic - delegates everything to the daemon.

---

## 2. Process separation & privileges

| Aspect        | GUI process (`LinFan.App`)     | Daemon process (`LinFan.Daemon`)         |
|---------------|--------------------------------|------------------------------------------|
| Rights        | user, **no** root rights       | **privileged** (root/admin/SYSTEM)       |
| Contains      | View + Controller + IPC client | Model (Core + Hardware) + IPC server     |
| Hardware      | **never** directly             | exclusively here                         |
| Start         | by the user, or at login (autostart, `--minimized`) | systemd / Windows service / by hand on macOS (no `launchd` service yet) |
| Crash outcome | daemon keeps its curves, manual overrides end | Linux: `ExecStopPost=` hands the fans back (`restore`); Windows: the failure actions restart the service, whose start restore sets the fans to 100 % (the crashed process's saved defaults are gone); macOS: no service yet |

Rationale: writing PWM needs elevated rights everywhere. Instead of running the whole GUI as root, the
slim daemon encapsulates the privileged part; the large UI codebase stays unprivileged.

**Two exceptions, and only these:**

- On Linux the GUI may start the installed daemon's `load-driver` through `pkexec` (a polkit password prompt) - loading
  the mainboard's sensor chip driver, which the daemon's sandbox forbids (§6). It is system setup, not control: it
  touches no fan, and the GUI process itself stays without root. Only the exact installed command is run
  (`SensorDriverCommand`, checked in the loader at the step that gets root).
- On Windows, "Install update" (`UpdateInstaller`) starts a release's setup, which raises its own UAC prompt. The GUI
  starts it unelevated (no `runas`) and is closed by it; the setup stops the service the usual way (fans to hardware
  auto) and starts the new GUI again as the original user (`/RELAUNCH`, `runasoriginaluser`). Only the setup of the
  release the update check found is run: exact asset name, a github.com download URL of this repo, size and SHA256 as
  the GitHub API lists them, the file held read-only from the check until setup ends or closes the GUI, the signature
  rule in `UpdateTrust` (SignPath Foundation always; unsigned only while the running build is unsigned - then trust rests
  on the GitHub API over TLS alone, accepted until releases are signed), and a version resource naming LinFan and this
  release (SignPath signs many projects under one name). Offered only for a copy installed by that setup and a GUI that
  is not elevated.

Any further privileged step the GUI starts needs an architecture decision of its own.

---

## 3. Data flow (one user action)

Example "user assigns a curve to a fan":

```
View (edit in the curve editor, then "Apply")
  → CurveEditorController.BuildConfig()
    → IpcClient sends saveConfig { config }                 ⟦process boundary⟧
      → Daemon: merges it into its own config (daemon-owned fields stay; a fan's minPwm only
        changes if the GUI changed it against the value the daemon reported - a calibration that
        landed meanwhile is kept), persists via ConfigStore, takes the change over at the next tick
        → from then on: CurveEngine drives the fan
      ← Daemon pushes a snapshot every tick (the config only when it changed, §4)
    ← Controller receives the snapshot, Dispatcher.UIThread → sets ObservableProperty
  ← View updates itself automatically via binding
```

Key point: the view **never** calls the model directly; the controller **never** calls hardware
directly. Each stage only talks to its neighbor.

While no main window is shown (in the tray, also when started with `--minimized` and a tray icon), the controller does not
read or apply snapshots (`MainController.SetWindowHidden`). Hiding also hands the settings' manual fan control and every manual fan
of the overview back to automatic - overrides have no owner, so this ends one another app set too - then asks the daemon
to pause the snapshots of this connection (`pauseSnapshots`, §4), so the app in the tray receives nothing. Showing a window
resumes them: the daemon sends its last tick at once (unless the connection already had it - then the next tick), and the
controller applies the first snapshot after the resume, never one read before the pause. If none comes within 10 s, the
app drops the connection - it reports itself lost and the next one starts unpaused. The daemon is unaffected - it keeps
ticking and controlling the fans.
The `MainController` outlives the window: going to the tray closes the `MainWindow` and frees it, and the next one is
built by `MainWindowHost` on the controller, so unsaved edits, the open area and the settings page survive it.

---

## 4. IPC contract - `LinFan.Ipc`

- Shared **DTOs/commands**, referenced by both app **and** daemon (single source of truth for the
  contract).
- **Transport:** a local Unix domain socket (Linux/macOS) or a named pipe (Windows). Serialization is
  NDJSON (line-delimited JSON), kept behind an interface (`IIpcClient` / `IIpcServer`) so it stays
  swappable.
- **Example commands** (`IpcCommand`): `saveConfig`, `setManualPwm`, `startCalibration`, `identify`,
  `setActiveProfile`, `acceptHardware`, `forgetHardware`, `setFailSafeTemp`, `setVerboseLog`, `setPlausibilityTrace`, `reload`; the daemon pushes one snapshot
  (state + current config + its own version, so the GUI can name a service that runs another build, + its
  over-temperature limit, the paths of its config and log file, the case type the firmware suggests and, on Linux, why
  the mainboard's sensor chip is missing - with the command that fixes it, which the GUI runs as root only in its exact
  installed form, see §2 and §6) per poll tick. The config travels only when it
  changed: each snapshot numbers it (`ConfigRevision`), and a client that asked for it on connect
  (`configOnChange`, sent by `IpcClient`) gets it only with a revision it has not had - `IpcClient` puts the last one
  back in, so its readers always see a config. A snapshot it cannot read - not valid for its contract, over its line
  bound, or of a revision whose config it never received - comes out as `null`, never skipped: the GUI then shows the
  data as unreadable instead of the last snapshot as current. A client that does not ask (an older GUI) gets it every
  tick.
- The daemon's log for the GUI's live view (Settings › Diagnostics) travels the same way: a client that asks for it
  (`logStream`, answered by the IPC server like `configOnChange`) gets in each snapshot the records it has not had
  (`IpcSnapshot.Log`, the first one all the daemon still holds - the last 1000, in memory only). Information and above;
  debug detail, among it one record per tick with what it did to each fan, only for 30 minutes after `setVerboseLog`
  and never in the file or the journal. Records of the IPC layer (connections with their peer, who sent which command)
  stay out: every group member reads the stream, the audit trail stays in the daemon's own log.
- The diagnosis ZIP asks for the daemon's log **file** (`serviceLog` with a request id the GUI picks - printable ASCII,
  `IpcCommand.RequestId` -, answered by the IPC server like `logStream`), but only from a daemon that reports it serves
  one (`IpcSnapshot.ServesServiceLog`; `null` from an older daemon, which the GUI then does not ask - no unknown-command
  warning in its log):
  - The daemon sets the reader (`IIpcServer.ServiceLogHandler`, `ServiceLogReader`) before the server starts. The server
    runs it on a thread of its own - never on a connection's reader, a pool thread or the control loop - one read at a
    time for all connections; whoever asked meanwhile gets that read's answer under their own id. A connection gets at
    most one answer every `IpcCommand.ServiceLogIntervalSeconds` (10 s; a request sooner is dropped), and a read that
    recent is sent again instead of reading anew. Only the start of a read is audited.
  - The answer goes only to the connection that asked, in the next snapshot queued for it (`IpcSnapshot.ServiceLog`, a
    payload of its own, never shared), serialized there on the control loop. Unlike `ConfigResults` it is in that one
    snapshot only: the connection's reader takes it, not the GUI's poll.
  - `ServiceLogReader` reads the rolled file and the current one from their newest end (4 MiB at most). On Linux and
    macOS it opens each with `O_NOFOLLOW | O_NONBLOCK` and reads only an entry that can seek and has a length - no link,
    FIFO or device. It drops the IPC layer's records with their indented exception lines, fail-closed in each file on
    its own: a line that is no record header belongs to the record before it, and lines before a file's first header
    go too. It then cuts the oldest records, at a record, until the text takes at most 4 MiB on the wire (JSON-escaped)
    and 2 Mi characters (the GUI's cap for a file in the ZIP). Without a text it names why: `NoFileLog` (`LINFAN_LOG`
    off), `Missing`, `Unreadable`.
  - The GUI waits at most 15 s (one answer serves 10 s) and writes the ZIP without the file when there is none,
    saying why in `info.txt`: no connection, a service older than the GUI, no answer in time, or the daemon's reason.
- The tray pause (`pauseSnapshots` / `resumeSnapshots`, answered by the IPC server like `logStream`) applies to one
  connection: a paused connection gets no snapshots until it sends `resumeSnapshots`, and every new connection starts
  unpaused. Resuming sends the daemon's last tick at once (the next one if the connection already had it), with the
  config if it changed and the log records the connection has not had; a tick broadcast while the resume held the
  connection follows right after it. A pause or resume that changes nothing does nothing. A paused connection does not count as watching
  the fans (`IIpcServer.HasWatchingClients`): once no unpaused connection is left, the daemon ends manual overrides. Its
  own `setManualPwm` is dropped - in the IPC server, the only place that knows which connection sent a command; `setFanAuto`
  still passes. A daemon that predates the pause logs the command as unknown and keeps streaming, so a client must not
  rely on the pause having worked.
- An import (`replaceConfig`) and a reset (`resetConfig`) carry a request id the GUI picks (`IpcCommand.RequestId`). The
  daemon answers it in `IpcSnapshot.ConfigResults` (`ConfigChangeOutcome`: applied; applied but corrected by the
  sanitizer, with the count; refused past its limits; superseded by a newer one before its tick; failed - the running
  config stays). The answer comes in the snapshot that carries the config it made and stays listed for the next ones
  (the last 8, from any connection - each GUI picks its own id), so a GUI that skips snapshots still finds it. A daemon
  that answers always sends the list, empty included: `null` means one that predates it, and the GUI then judges by the
  config the daemon reports back.
- On a Unix socket the server never takes over an endpoint another daemon holds (`IpcEndpointInUseException`, see §7;
  the Windows pipe instead retries until a squatted name is free), and it
  logs every connection with its peer (Linux: uid/gid/pid) and every config change, device action and the first manual
  PWM command with the connection that sent it - the members of the group all have the same authority.
- Only serializable DTOs cross the boundary - **never** pass Core service objects through.

---

## 5. Threading

- **Daemon:** one poll loop (~1 s, configurable) reads sensors, applies curves, writes PWM, checks the
  watchdog. Hardware calls run here, never blocking in a UI context.
- **Windows service:** `LoopHangWatchdog` runs on a thread of its own (not the pool) and fires when the loop stops
  beating for 30 s (§7.6).
- **GUI:** everything on the UI thread; incoming IPC updates are marshaled via
  `Dispatcher.UIThread.Post(...)`.
- No blocking hardware/IPC call on the UI thread.

---

## 6. Hardware backend contract

### 6.1 Interface and general rules

```csharp
public interface ISensorBackend : IDisposable
{
    IReadOnlyList<SensorDescriptor> DiscoverSensors(); // find sensors (temperatures, tachometers)
    double ReadValue(SensorId id);                     // RPM / °C
}

public interface IFanController : IDisposable
{
    IReadOnlyList<FanDescriptor> DiscoverFans();       // find PWM channels
    bool    CanControl(FanId id);                      // controllable? (otherwise read-only)
    FanMode GetMode(FanId id);
    void    SetMode(FanId id, FanMode mode);           // Manual / Auto
    byte    GetPwm(FanId id);
    void    SetPwm(FanId id, byte value);              // 0..255
    void    RestoreDefaults();                         // fail-safe / on shutdown
}
```

- "Not controllable" is a **regular state**, not an error - the UI shows such channels as read-only, with the
  reason the backend gives in `FanDescriptor.ReadOnlyReason` (`null` = controllable or unknown).
- `Dispose` restores every channel like `RestoreDefaults()`, but only once the instance has written one
  (`SetPwm`, `SetMode` to manual): a read-only process - the CLI's `list` as root - leaves a running daemon's fans
  alone. After `Dispose` a manual write throws `ObjectDisposedException`; callers serialize writes and `Dispose`.
- A manual write that fails part-way (manual mode set, value refused) hands the channel back like `RestoreDefaults()`
  before it throws - otherwise it would stay manual on its old value with nothing to undo it.
- `GetMode` is for display only. A mode that cannot be read right now throws `IOException` (the snapshot shows
  `Unknown`, the CLI `?`) - never a guessed `Auto`. How Linux maps its modes: §6.2.
- **Full speed instead of auto:** a backend that sets the full speed itself when it refuses auto - a mode-group member
  kept manual (§6.3), a Windows channel whose firmware auto is not trusted (§6.4) - throws the `NotSupportedException`
  subclass `KeptAtFullSpeedException`. The loop reports a fan as full speed (`FanControlState.FullSpeed`) only where
  that is known:
  - that exception;
  - its own full-speed hand-back, while the channel still reports no auto mode and nothing has written it since;
  - a pump without a curve;
  - a driven fan whose auto failed and which it set to full speed instead.

  A restore's full speed is not confirmed (it may have failed, the device may have come back since): such a fan shows
  as hardware auto.

### 6.2 Linux

- Reads/writes `sysfs` (`/sys/class/hwmon/...`); `pwmN_enable=1` for manual; hardware auto is the firmware's own mode
  where it is known, else 2.
- **Hand-back mode:** the first LinFan process of a boot that writes a channel records the mode the channel had before
  (`/run/linfan/auto-modes`, root, 0600, atomic).
  - An entry is never overwritten, only a rescan that finds another device at the id replaces it - the same device
    after a driver reload keeps it, its registers still hold LinFan's values.
  - Every hand-back of that boot uses it - restore, `SetMode(Auto)`, the roll-back of a failed write, the CLI `restore`
    behind `ExecStopPost=`: on nct6775 chips 2, 4 or 5 (SmartFan IV, where the BIOS keeps its curve; its Thermal
    Cruise 2 often has target temperatures of 0 °C), on any other driver only 2.
  - A recorded mode the driver refuses (nct6775 takes 5 only with valid trip points) falls back to 2, then to full
    speed. A refused mode is not tried again in that process (nct6775 logs two kernel errors per try).
  - The file is read only if it is a regular file of the daemon's user that no one else can write, and only entries
    that match the channel's bus address and an auto mode of its driver.
- **Hand-back from full speed:** a channel gets 255 right before its auto mode, on every path above. The firmware takes
  over from the value it finds, and one that sees no reason to raise it leaves a stopped fan standing (measured on an
  NCT6776: Thermal Cruise held PWM 0 for over 40 s, well below its target temperature).
  - Always on a channel this instance drives, whatever its mode reads. On any other where the mode reads 0 or 1 or is
    unreadable - 0 (full speed) is no proof: nct6775 may report it from its cache after a lower value was written.
  - The loop's repeated `SetMode(Auto)` does so once until the mode has read auto, a restore every time.
  - A refused 255 is tried once more and does not stop the hand-back; the channel is then named in the restore's problems
    or a `RuntimeWarning`.
  - The fan is loud until the firmware has brought it down (that chip: about one PWM step a second) - also at a system
    shutdown, unlike Windows (§6.4). Accepted: the restore does not know why the daemon stops.
- **Channels without an auto mode:**
  - nzxt-kraken3 has no auto mode to hand back to - its 2 uploads the driver's zero-filled curve: `SetMode(Auto)`
    throws `NotSupportedException` and a restore writes 0 (the driver's full speed).
  - A channel without `pwmN_enable` (corsair-cpro, aquacomputer) takes manual as a no-op - the value write drives it;
    it has no auto mode (`SetMode(Auto)` throws `NotSupportedException`, a hand-back gives full speed).
- **Read-only channels:**
  - `thinkpad_acpi` loaded without `fan_control=1` refuses every write, root's included: its channel is read-only, with
    a startup warning.
  - A `pwmN` without any write bit is one the driver takes no writes on (nct6683, corsair-psu, amdgpu RDNA3+):
    read-only (`NoControlInterface`), root included - `access(2)` would let root through and the driver refuse every
    write.
  - A read-only channel refuses `SetMode(Manual)` before any write - its `pwmN_enable` may still be writable; a restore
    hands one that something else left on manual to the firmware.
- **Modes as `GetMode` reads them:** `pwmN_enable` 1 is `Manual`, 2-5 `Auto`, 0 (full speed, nothing regulating)
  `Manual`, any other value unknown; a channel without a control mode reports `Auto`, `Manual` while this instance
  drives it (until its hand-back).
- **Unreadable readings:** a reading is `NaN` (unreadable) where the driver flags it (`tempN_fault`/`fanN_fault` = 1;
  an unreadable flag is no fault) and where a Super-I/O chip (nct6775/nct6683, it87, w83627ehf, f71882fg) reports an
  open input:
  - −128 °C always;
  - 127/127.5 °C only on a channel that read −128 in this process - an open input flips between them, while 127 is
    also where a real saturated sensor ends, and one already saturated when the process starts still trips the
    fail-safe.

  Other drivers keep every value (a GPU or NVMe at 127 °C is real heat). The loop, the guards and the CLI all read it
  so; the control loop also counts a sensor that read near the limit before it turned unreadable as blind (§7.1).
- **Enable handling:** `SetPwm` reads `pwmN_enable` fresh before each value write and skips writing `1` only where it
  reads a clean `1` on a channel this instance set to manual itself within the last 30 s (gpd-fan sets full speed on
  every `1`, dell_smm makes a slow SMM call; a driver may read the mode from a cache, so it is re-asserted at that
  interval).
  - A held channel, a write to 255, an unreadable mode and a manual left by someone else always write it, as does
    `SetMode(Manual)`.
  - A mode other than `1` on a channel this instance set to manual (and has not handed back since) was set by something
    else - firmware, a CLI `auto` - and raises a `RuntimeWarning` after the writes, at most every 10 minutes per
    channel; the write puts it back. `0` does not warn: it is full speed, and nct6775 reads its own manual at PWM 255
    back as `0`.
  - A write-only enable is written every time - except a group's (§6.3), at most once a second.

### 6.3 Linux: dell_smm mode group

- **Detection:** dell_smm on a model with `auto_fan` has one write-only `pwm1_enable` (0200) that switches BIOS control
  for every fan; the other channels have none. Recognised by that layout - `pwm1_enable` and not an enable on every
  other channel, one fan included - not by the enable's mode. A model with an enable per fan forms no group.
- **Controllability:** a member or a shared enable that cannot be written makes the whole group uncontrollable; a
  restore still writes `2` to such a group once per call where the enable takes writes and no member is held (an
  earlier run may have left it manual).
- **Manual writes:** the channels form one mode group sharing that enable, whole or not at all. A manual write to any
  member - `SetMode(Manual)` included - writes `1` (at most once a second unless held or full speed: each write is an
  SMM call of up to ~500 ms) and parks every member this instance does not drive at full speed, again every 30 s and
  after a `1` that came 5 s or more after the last one (the BIOS may have taken the group back unseen), also members
  the loop never visits (no config entry).
  - A member that cannot be parked hands the group back to the BIOS and fails the write; next to a held member it is
    warned about and retried with each write instead.
  - A held member's roll-back parks its siblings too.
- **Mode:** a member's mode reads as manual while this instance drives the group, else as unknown.
- **Write failures:** a member whose writes fail at runtime swings the group between manual and the BIOS - both safe -
  until the loop's back-off rests its curve (three failures, then one try a minute); a manual value never rests and
  swings with every tick.
- **Hand-back of one member:** it writes `2` only once no other member is driven and none is held - a pump on any
  header keeps the group manual and its siblings at full speed, also in a new process that never wrote it (the CLI
  `restore`).
  - Until then `SetMode(Auto)` sets the member to full speed and throws `KeptAtFullSpeedException` (it has no reachable
    auto; the callers' full-speed fall-back write does not count as driving it). After that first hand-back the loop no
    longer drives such a member and shows it as full speed.
  - The loop's repeated `SetMode(Auto)` skips a member it set to full speed itself within 30 s, and `2` within 30 s of
    the last.
- **Restore:** a restore relies on neither of those skips: it hands every group back as a whole after every other
  channel, `2` once per call, full speed to every member a held one keeps manual.
  - A restore reports a group that cannot be controlled and might stay manual: one with a held member, or whose enable
    takes no writes.
- **A member that takes no full speed** while the group stays manual hands the whole group back - `2`, warned about;
  if refused, or next to a held member, manual with every other member at full speed, reported as a failure.
- **Locking:** the group's bookkeeping lock is held across SMM calls, so nothing that must not stall waits on it
  unbounded.
  - A restore waits 500 ms (after the daemon's own 500 ms on the hardware gate), then writes beside it without
    bookkeeping: `2` once per call, or full speed for each member a held one keeps manual.
  - A held member's write (the pump guard's restore, a held member's roll-back) waits 500 ms as well, then writes `1`
    and full speed to every other member.
  - A rescan that finds a member come or go does not take the lock.
  - Each of these makes the next call under the lock forget every group's bookkeeping.
  - A manual write that began before a restore and reaches the group only after it fails before any write instead of
    turning the group manual again - except for a held member, whose manual full speed is what the restore wants.
- **From full speed:** before a group's `2`, 255 goes to the members this instance drives, or to all of them while it has
  no record of the group (a new process) or its last hand-back failed altogether. A restore repeated every tick therefore writes no value again, and one that
  writes beside a blocked gate sends only the `2`. A refused 255 is neither
  retried nor reported here (each write is a slow SMM call).

### 6.4 Windows

- `LibreHardwareMonitorLib` 0.9.6 (`Control.SetSoftware(percent)`).
- **PWM on a Super-I/O channel:** LHM turns the percent into the chip's byte as `(byte)(percent * 2.55f)`, truncating.
  Earlier versions sent whole percents, which landed up to two steps below the requested byte (the pump floor 77 as 76)
  or one above it (32 as 33). `ToPercent` sends the chip the larger of the two: never below the request, and never below
  the duty a calibration made with the whole percent measured at - a start point sent one step lower made a chipset fan at
  the edge of its range run erratically. `ToByte` reads back the byte the chip got (at most one step above the request).
  GPUs and USB controllers convert in their own ways and get whole percents. Off LHM's software mode `GetPwm` reads the control sensor (the chip's current duty), not the last value
  written.
- **Hand-back:** LHM's `SetDefault()`, checked against LHM's own mode flag; throwing or left in software mode → full
  speed. The flag is no proof: LHM sets it before the chip's handler runs, so the check only sees a throw.
  - A channel LHM holds in software mode is therefore set to 100 % right before `SetDefault()` - a hand-back that
    silently does nothing (busy ISA bus) leaves full speed, not the last curve value; where LHM's restore writes back
    saved registers, those win.
  - A channel LHM does not hold gets no such write.
  - Not at a Windows shutdown or restart (§7.6): the 100 % only made the board's fan logic ramp down from full speed
    while the PC powered off. Every other full speed stays.
- **Chips whose restore LHM 0.9.6 gets wrong** (`WindowsLhmBackend.HasUnreliableAuto`): NCT6683D/6686D/6687D(-R) (the
  manual bit stays set while the flag reads auto) and the Winbond W836XX (the restore never runs).
  - A channel this process has written is handed back at full speed on every path (`SetMode(Auto)` throws
    `KeptAtFullSpeedException`), and the LHM computer is not closed once one exists (`Computer.Close()` below).
  - A channel it never wrote keeps `SetDefault()` - a no-op there - and stays on firmware auto.
  - The full speed lasts until LinFan drives the fan again or the PC restarts; a later LinFan process shows such a fan
    as hardware auto (LHM's flag).
  - A test pins LHM 0.9.6, so an update re-decides the chip list.
- **USB fan controllers** (any control outside the Super-I/O and the GPUs, `HasFirmwareAuto`): LHM 0.9.6 has no
  automatic mode for them - its `SetDefault()` sends a fixed value (ARCTIC 30 %, NZXT GRID+ V3 40 %, Kraken Z 40 %,
  its pump 60 %, Razer 50 %) or nothing (Kraken X keeps the last value). `SetDefault()` is never called on them.
  - A written channel is handed back at full speed like an affected chip's. So an identify or tachometer-mapping run
    that wrote such a channel leaves it at 100 % when it hands it back.
  - One never written is left as it is while the defaults are trusted - unlike Linux, where a channel without an auto
    mode always gets full speed - and `SetMode(Auto)` on it throws a plain `NotSupportedException` without a write
    (callers that drove it write the full speed).
  - After a crashed predecessor (untrusted) every such channel goes to 100 %.
  - A start warning names the device. The GRID+ V3 is the exception LinFan cannot avoid: LHM's own constructor sets
    its fans to 40 % at every open.
- **Read-only:** AMD GPU fans (LHM drives them only through ADL Overdrive 5, which current Radeon drivers ignore -
  measured on an RX 6600 XT and an RX 9070; older cards whose driver still honours it lose the control too) and the
  ARCTIC Fan Controller (every packet carries all 10 channels from a buffer that is 0 until LHM read the device once,
  and the writes go through a background thread that dies with the process).
  `WindowsLhmBackend.WithoutIneffectiveControl` lists both without their control, with the reason `NoControlInterface`.
- **`Computer.Close()`** is skipped:
  - while LHM lists any control outside the Super-I/O and the GPUs, read-only ones included: the ARCTIC's `Close()`
    sends 30 % to all of its channels, written or not;
  - once a written channel of a chip with an unreliable restore exists (above): `Close()` runs the same restore;
  - while a held channel (a pump, §7.4) has been written: `Close()` runs `SetControl(i, null)` per Super-I/O channel,
    which on an IT87XX writes back the registers LHM saved at its first software write (read in the
    LibreHardwareMonitorLib 0.9.6 source; Nct677X and F718XX do the same).

  In 0.9.6 (PawnIO, no WinRing0 service) `Close()` only closes LHM's device handles and mutexes, which the end of the
  process closes as well. The library has no finalizer, so ending the process leaves the register as written; what the
  board firmware does with it afterwards is unverified (live test).
- A process that never touched the hardware (CLI `list`, a dry run, with or without the crash marker) hands nothing
  back on dispose.
- **Temperatures read through PawnIO:** a temperature at or below 0 °C is `NaN` where LHM 0.9.6 reads it through
  PawnIO - the CPU's, the Super-I/O chip's and the ASUS embedded controller's (`/lpc/ec/`).
  - A failed PawnIO call returns zeros (PawnIO missing, not started, no rights, a failing ioctl), which LHM turns into
    0 °C, on offset CPUs into −10 to −27 °C, on AMD family 0Fh down to −49 °C.
  - As a cool die it would idle a CPU curve's fans and hide the CPU from the watchdog (Super-I/O: a PawnIO failure
    while running, e.g. CPUTIN; an open input now shows "n/a").
  - The sensor stays in the catalog and reads again once PawnIO answers; fan speeds keep their 0, GPU and
    USB-controller temperatures are not read through PawnIO.

### 6.5 macOS

- IOKit/SMC (`F*Tg`/`F*Md`); controllable as root (validated on Apple Silicon; Intel Macs use the same path, untested)
  where the channel has target and mode keys - a channel without them is read-only (`NoControlInterface`), root or not.

### 6.6 Ids and sensor id migration

- **Linux ids** are `chip/channel`; a chip name that several devices share takes the device's bus address
  (`chip@address`).
  - For a chip on a class device (`nvme0`, a Wi-Fi `phy0`, numbered in probe order, which can swap between boots) that
    is the address of the bus device under it - two NVMe drives are `nvme@0000:01:00.0` and `nvme@0000:22:00.0`. A
    class device is one whose subsystem is a `/sys/class` entry; a bus device keeps its own address, so no fan id
    changed.
  - An i2c client (a DIMM's spd5118 or jc42) is named after its bus number, which follows the order the adapters
    register in. Below a PCI or ACPI controller its address is that controller, each adapter by its place among its
    siblings and the client by its address (`spd5118@0000:00:14.0-i2c0-0050`; a mux that is an i2c client itself, such
    as a pca954x, is walked the same way) - only for a chip without fans, so no fan id changes there either. Below a
    platform device (an LPSS designware, an i2c-mux-gpio), whose own name carries a probe-order number, it keeps the
    bus number.
  - Adapters or a chip directory that cannot be listed right now count as "cannot tell", never as the other form.
  - Known gap: an adapter that fails to register on one boot moves its later siblings' places, and with no fingerprint
    for i2c nothing notices that a DIMM's id now names another module (the over-temperature watchdog still reads every
    sensor).
- **Sensor id migration** (`SensorIdMigration`, on load and on every config change, then saved): the daemon moves
  entries saved in the earlier forms (`nvme@nvme0/temp1`, `spd5118@5-0050/temp1`) that the backend no longer reports to
  the id it reports now.
  - A class device is matched by the same recorded device and channel.
  - An i2c client is matched by chip, client address (the DIMM's slot) and channel - only where the config's earlier
    ids of that chip name one bus and the detected ones one segment: an address names a slot only within a segment.
  - It moves the entry, every curve source, a fan's speed sensor and calibration sensor - only onto a sensor the config
    does not refer to yet, and only where that is unambiguous both ways (two drives of one model stay as they are).
  - A save that brings an old id back (a GUI open across the update) follows the moves of the run.
  - Only sensors: fan ids do not move, so a pump never changes its protection that way.

### 6.7 Device fingerprint

- Each descriptor names the device behind it (`Device`: a name and a fingerprint): on Linux the chip name and, through
  the hwmon `device` link, the PCI ids (`pci:vendor:device:subsystem-vendor:subsystem-device`, for a class device such
  as `nvme0` or a Wi-Fi `phy0` those of its parent) or an NVMe model (`nvme:<model>`); on Windows LHM's hardware name;
  on macOS `SMC`.
- It is read once when the channel is found (at construction or by a rescan), best-effort: whatever cannot be read
  leaves the fingerprint `null`, and reading it never throws and never changes ids, names or `CanControl` - the same
  scan serves the CLI `restore` behind `ExecStopPost=`.
- It names the model, not the unit, and never carries a serial number.

### 6.8 Hardware rescan

- **Hardware that shows up later** (`IHardwareRescan`, Linux and Windows; macOS's fan count is fixed): the daemon asks
  the backend every 5 s on the loop thread, in its own guard outside the tick (not while the hardware gate is stalled).
  A rescan only adds - a channel is never removed and never changes its id during a run.
- **Linux:**
  - A hwmon chip loaded or plugged in later is added; a known chip keeps its key, a newcomer whose name is taken gets
    the address form (the next start gives both that form).
  - A chip whose directory went away or now holds another device (the kernel reuses `hwmonN`) is detached: its channels
    stay listed, read NaN and refuse writes, so a lost temperature still counts toward the fail-safe and no write lands
    in another device's files. `RestoreDefaults`/`Dispose` skip them and name each controllable one in
    `LastRestoreProblems` (state unknown).
  - A device that comes back takes over its ids: one with the same name and bus address, or - a USB HID address carries
    a per-connection counter - the only detached chip of its name while no present one has it.
  - Only a name or address that reads cleanly counts as another device; a directory whose `name` or `device` link does
    not read right now waits for the next rescan.
  - Not detected: a driver reloaded within one rescan interval under the same `hwmonN` - it looks unchanged.
- **Windows:** LHM lists a fan's speed sensor only once it read a speed above 0 - the rescan adds it and pairs it to a
  fan that had none; an existing pairing stays. Hardware LHM finds only when opened again (a USB controller) still
  needs a restart.
- **Report:** a rescan reports the fans that are new or came back (`HardwareRescan.Appeared`) and those that went
  (`Lost`). The daemon then refreshes what commands check against (`setFanTachometer`), the hardware-change report,
  and logs the change (the sensors of a device that went or came back one line per device, `SensorsLost`/`SensorsBack`,
  Linux only - a sensor-only chip shows nowhere else but as NaN). A fan output reported lost stays marked gone in the
  snapshot (`IpcFan.Gone`) until a rescan reports it appeared again; only the Linux backend reports lost outputs.
- **An appeared controllable fan:**
  - Without a config entry it is handed back like the start restore does - hardware auto, full speed without an auto
    mode or while auto fails, auto tried again every tick until it goes through; not in a dry run, and held while an
    identification or coupling runs.
  - One with an entry is the loop's (`ControlLoop.ChannelAppeared`): it forgets its hysteresis (not the pump watch) so
    its curve writes it in the next tick, and a controllable one counts as driven, so wherever no curve drives it (none,
    switched off, missing, unreadable source, left alone) it is handed back once - hardware auto, or full speed on a
    channel without an auto mode instead of its power-on value.
  - Both full-speed hand-backs only where the backend reports the appeared channels' state as unknown
    (`HardwareRescan.AppearedStateUnknown`; Linux: a device that came back). Windows reports `false`: a channel LHM
    lists late was never touched by the process, so - as at the start - one without an auto mode (a USB controller) is
    left as it is.
- **Config and GUI:** the device stamp of an entry first detected this way follows with the next saved change. The
  GUI's editor appends rows for new fans and sensors without counting them as an edit; the setup assistant shows them
  when it is opened again.

### 6.9 Mainboard sensor driver

Linux: Super-I/O drivers; Windows: PawnIO.

- **Why:** the Super-I/O drivers (nct6775, it87, nct6683, w83627ehf, f71882fg) do not load by themselves, so a desktop
  board may show neither its fans nor its temperatures.
- **Report (Linux):** the daemon reports why (`IpcSnapshot.SensorDriver`, read again with each rescan, never failing
  the tick), only on a machine whose firmware says desktop or server (a laptop's fans hang off its EC; a VM, a mini PC
  or a board without DMI may have no Super-I/O chip at all) and only while no Super-I/O chip and no board-level fan
  driver (dell_smm, asus_wmi_sensors, asusec, hp_wmi_sensors) is bound:
  - no such driver loaded (`NotLoaded`, with the command that fixes it), or
  - one loaded without a chip (`LoadedWithoutChip` - it87 next to an ACPI firmware that claims its registers;
    `ignore_resource_conflict=1` would let both access the chip, LinFan only explains that).
- **The fix, `load-driver`:** the daemon cannot load a module itself (`ProtectKernelModules=`, `ProtectSystem=strict`),
  so the fix is the CLI's `load-driver`, run as root outside the sandbox - from the setup assistant and Settings ›
  Diagnostics through `pkexec` (the one privileged step the GUI starts itself, §2), with the daemon's own executable
  as the GUI's argv.
  - It tries the drivers in turn (only while no chip is bound - nothing else uses the Super-I/O ports then), keeps the
    first that binds a chip, unloads one it loaded without, and writes it to `/etc/modules-load.d/linfan.conf` (a chip
    already bound by hand is recorded by the module that binds it, only if that is one of the five - never a driver
    from outside the kernel); the running daemon's rescan then adds the chip.
  - Exit 4: no driver found a chip; 5: a driver refused with EBUSY - the firmware claims the chip, explained like
    `LoadedWithoutChip`.
  - It touches no fan and may run next to the daemon. Drivers outside the kernel (it87 for IT8688E and newer,
    nct6687d) are only named.
  - The GUI runs - and shows to copy - only the installed daemon's exact command
    (`/opt/linfan/LinFan.Daemon load-driver`, or `dotnet` from a system directory with `/opt/linfan/LinFan.Daemon.dll`;
    `SensorDriverCommand`, enforced again in the loader): a process of the user could answer on the daemon's socket,
    and a root prompt must never be for another program or one the user can change. A development build offers
    neither; the CLI's help names the command.
- **The GUI card** sits on the assistant's welcome page (whose fan and sensor lists are rebuilt while the user has not
  left it, so a loaded driver's fans show up) and in Settings › Diagnostics, one controller for both; while no driver
  is loaded and the card has a load or its command to offer, the overview's hint list leads there.
  - The user can hide the card ("Don't show again", any hint, not while a load runs) - a GUI setting per user
    (`ui.json`), keyed by the cause and the driver it names: only `LoadedWithoutChip` and `NotInstalled` name one, so
    every `NotLoaded` hint shares one key and a different cause or driver shows again. Hiding drops the overview hint
    at once, and Diagnostics keeps a line that brings the card back.
  - A load that gave up (exit 4 or 5) is remembered there too, under the same key: after a restart the card opens in
    its info state (try again, hide) and the overview stays quiet; another hint, or none while connected, forgets it.
- **Windows:** the same report (`Problem` `NotInstalled`, `Driver` `PawnIO`, no command) comes from the backend
  (`IBackendDiagnostics.MissingDriver`) when PawnIO is missing or older than 2.0. It is a start snapshot: `Rescan()`
  does not reopen LHM, so the hint stays until the service restarts - only then is the chip there. The card links the
  app's own constant https://pawnio.eu (never a page named over IPC; another driver to install gets the generic text
  and no link), and the overview line is a notice.
- **Saved entries the driver hides:** while the overview shows a driver line (Linux `NotLoaded`, Windows PawnIO), it
  leaves out "saved entries … not detected": its "Review" would invite deleting the entries of the fans the driver
  hides. Once the card is hidden or a load gave up, those entries are listed again - that line is the only way to the
  hardware dialog.

---

## 7. Fail-safe (daemon)

### 7.1 Watchdog and triggers

- The **watchdog** checks the temperature limits (and, with pumps, their speed) every tick.
- Triggers are: over-temperature, no readable temperature for a few ticks ("blind" - also when a sensor that last
  read near the limit turns unreadable, until it reads again), a stopped pump (§7.4), and an internal error of the
  tick.
- Trigger → **safe state**: fans to 100 % or `RestoreDefaults()` (hardware auto mode).
  - **Exception (Windows, §6.4):** a USB fan controller channel without an automatic mode that this process never
    wrote is left as it is while the saved defaults are trusted - LHM's hand-back would send a fixed 30-60 %. On
    over-temperature such a fan (no curve, never driven) therefore keeps whatever another tool or the controller set,
    possibly low; on Linux the same channel gets full speed. Accepted: LHM's hand-back would only set a fixed value,
    which is no better.
- A GUI that disconnects or pauses in the tray no longer watches (`HasWatchingClients`). That is no trigger: the curves
  keep running. Manual overrides end once no app watches any more.

### 7.2 Limit and suggestion

- The over-temperature limit (`AppConfig.FailSafeTempC`, default 90 °C) belongs to the daemon: a GUI save never
  changes it. Only `setFailSafeTemp` does, within 60-105 °C (`IpcCommand.MinFailSafeTempC`/`MaxFailSafeTempC`); the
  sanitizer accepts 40-105 °C, so a value written into the file by hand may lie lower - the GUI shows it and changes
  it only when the user moves the slider. The GUI offers it neither offline nor in a dry run.
- The GUI suggests a limit 3 °C above the CPU's throttle point (Tjmax), at most 105 °C, where that is known for certain
  (`FailSafeSuggestion`), else the default:
  - Intel's from `coretemp` (`temp1_crit`, Linux only - on Windows it sits in an MSR);
  - a few desktop Ryzen by name (k10temp reports none; mobile, PRO, APUs, Threadripper and Ryzen 1000/2000 with their
    Tctl offset are left out).
- The daemon reads the CPU once at start and reports it (`IpcSnapshot.CpuName`, `CpuThrottleTempC`) with the highest
  limit it accepts (`MaxFailSafeTempC`; a daemon without it takes 100 °C at most, and the GUI's sliders stop there);
  nothing on the fan side reads it.
- The limit applies to every sensor, not only the CPU - the suggestion text says so. The setup assistant starts a first
  run from the suggestion and sends a limit with "Finish" only when it changed; Settings › Program resets to it.
- A Ryzen 7000/9000 runs at its throttle point by design, so above a known one the overview's "near the limit" notice
  counts only readings past it.

### 7.3 Setpoint refresh and write failures

- **Refresh:** a setpoint the curve's hysteresis holds (or that `CurveHolding` keeps while the source is unreadable) is
  written again once it is 30 s old (`ControlLoop.LatchRefreshInterval`): the curve's own value - never what the
  channel reads back - after an explicit `SetMode(Manual)`, since a driver may read manual from a register cache while
  the hardware is not. A firmware that takes a channel back (an EC after resume, a BIOS SmartFan reset) is undone
  within 30 s.
  - The refresh never lowers a fan: one reading back more than 8 above its setpoint (an EC cooling harder) is left as
    it is.
  - A pump is never held by the hysteresis - its setpoint is written every tick, also while its source is unreadable.
  - On Windows the refresh does not reach the register: LHM 0.9.6's `Control` raises its write only when mode or value
    change (read in the source), so a firmware, another tool or a controller that took the channel back is not undone
    until the curve value changes.
- **`CurveHolding` never holds a fan blind below where it starts:** a held setpoint below the calibrated start point -
  a silent stop included - is replaced by the start point - the fan's minimum where that is higher - (kicked first where the silent stop concerns the fan) and
  held there - unless something else runs it clearly faster already (more than 8 above it, as for the refresh), which
  no write lowers.
  - A fan without a calibrated start point whose held setpoint is 0 is handed back like one with no setpoint.
  - A curve step that fails unexpectedly on a fan the curve left below its start point (or at 0 without one), or on one
    the silent stop stopped or kicked and has not seen turn since, hands it back too, instead of leaving it there.
- **Partial source loss** (some of a curve's sources give no value, the others still do; `ControlLoop.InputOf`): the
  curve runs on the others, but its input never falls below what it was the last tick all of them read - under Max as
  under Avg, before smoothing. The lost one may be the hot one, and once it reads nothing the watchdog no longer sees it
  heat up (the near-limit blind rule, §7.1, covers only a sensor lost while already near the limit).
  - The floor exists only after a tick with every source readable, keeps across config changes and restores that leave
    the curve's source set and mix as they were, and is not used for another set or mix. The others may still raise
    the input. A total loss keeps it; that case is the hold above.
  - While the loss lasts the curve's fans neither stop (silent stop) nor run below their calibrated start point - floor
    or not, a source that never read included - and the hysteresis band never holds them below that. A fan without a
    calibrated start point the curve would put at 0 goes to firmware auto and stays there until the input is a band
    above where it was handed back, or until a config change or restore (it is judged anew then). Above 0 such a fan
    gets the curve's value, which may be below its stall point - only a calibrated start point is a floor. Pumps keep
    their floor (§7.4).
  - The snapshot reports such a fan as `Curve`, or - handed to firmware auto - `HardwareAuto` with the curve's id. The
    loss itself travels per curve (`IpcSnapshot.CurveInputs`, from `ControlTick.CurveInputs`): the sources without a value
    and the input in effect, floor and smoothing included. The GUI shows those. It works them out from the sensor
    readings only for a curve the daemon did not evaluate (off, or something else drives all its fans), an edited curve
    whose sources or mix the daemon does not run, and an older daemon.
- **Write failures:** a curve write that fails three times in a row (`ControlLoop.WriteFailureLimit`; the Linux backend
  hands the channel back after each failed write, so it would flip between manual and auto every tick) makes the loop
  hand the fan back itself - firmware auto, else full speed - and leave it alone for 60 s (`WriteRetryInterval`),
  reported as a failed write, with a warning in the log each time it is handed back.
  - Only once that hand-back went through: a fan whose state is unknown is written every tick. A pump never rests.
  - The count starts over on a success, a manual value that went through, an owner releasing the fans (calibration,
    identification, coupling - they wrote the channel meanwhile), a config change (`ConfigChanged`), a restore of
    every fan (`ResetFilters`) or the fan's hardware coming back (`ChannelAppeared`). After the 60 s one more try, and
    a failure rests it again at once.
  - It is loop state only: `RestoreDefaults`, the fail-safe hold and `CanControl` never consult it. Manual values are
    not rested - the user sees each failure.

### 7.4 Pumps

- **Water pumps** (`FanConfig.IsPump`, set by the user - a pump on a mainboard header is an ordinary fan channel to the
  backend; the flag alone decides, no water-cooling switch). A pump is **never written below 30 % (PWM 77)** and
  **never handed to firmware auto**: its auto curve may stand it still, so every path that would hand it back
  (`SetMode(Auto)`, `RestoreDefaults`, a curve-less fall-back) leaves it manual at full speed.
- **After a sleep** (§7.6) every pump is written to full speed in the next pass and kept there for 10 s
  (`ControlLoop.PumpResumeHold`), written every tick, before its curve or a manual value takes over: it may have lost its power and has to
  start again. A pump latched before the sleep stays latched.
- That is enforced in one place, `PumpGuardFanController`, which sits directly on the backend *inside* the daemon's
  synchronizing wrapper (the wrapper's own type checks must still find it) and never throws from `RestoreDefaults`
  (`PumpProblems`).
- **Device actions:** a pump is not stopped to be calibrated (the ramp runs from 100 % down, a stall sends it straight
  back to 255 and the start point gets one step of margin); identification and the speed-sensor coupling leave it
  alone; the CLI `set` refuses it.
  - After a stall the calibration holds the pump at 255 until it reads turning, at most 10 s, before it hands it back:
    the loop would otherwise set the new start point while it still stands. A watched pump that keeps standing trips the
    standstill fail-safe meanwhile; that cancels the calibration and discards the measurement, the pump stays latched at
    full speed.
  - A change of the pump set cancels a running coupling or identification (whose restore then puts a newly marked pump
    on full speed) and a calibration of a fan whose marking changed.
  - Calibration and coupling discard a result whose fan's (or, for the coupling, any) marking differs when the run ends
    from its start - it was measured with other writes floored than it assumed.
- **Calibration minimum:** a recalibration raises a pump's minimum to its new start point and never lowers one the user
  set higher (`PumpProtection.MinAfterCalibration`); never below the 30 % floor. A fan takes its start point as minimum.
- **Marking in the GUI:** the GUI locks the switch while the daemon is offline or a device action runs.
  - While the editor marks a pump the daemon does not run as one yet, the GUI holds every device action and manual
    control back - settings, overview and setup assistant (the daemon would run them on a pump it does not know of);
    un-marking locks nothing.
  - A marking the daemon got from elsewhere (the file, a reload) is taken into an editor row the user left alone, so a
    later save does not send the old value back.
  - Every build offers the marking on each controllable fan, in the settings and in the setup assistant. The
    assistant saves it at once (its draft is only saved on Finish), so it is in force before any calibration there; a
    marking still on its way locks the assistant's device actions the same way. Un-marking is saved at once too and
    locks nothing. A row's switch waits for its own save to come back (or to fail, or to be overdue), so no row has
    two saves on their way - the daemon keeps only the newest pending save, and an earlier one's echo could otherwise
    be taken for the later one's.
- **Watch:** `PumpMonitor` watches its speed sensor - only a verified one (own coupling or the calibration's sensor;
  the backend's pairing may name a case fan's tachometer), otherwise the pump is listed in `ControlTick.UnwatchedPumps`
  and only the floor protects it.
  - A standstill (< 100 RPM) counts after 3 ticks **and** 4 s, an unreadable speed after 5 ticks and 10 s.
  - A **tach glitch** (`TachGlitch`) is a reading above 3 × the fastest speed the calibration measured with that
    sensor, at most 20,000 RPM - a nearly empty pulse count, seen at 25,000-43,000 RPM on a Nuvoton chip. For the pump
    watch it is never a turn and does not break a standstill streak.
  - Every reading that is no turn - unreadable, glitch or standing, in any mix - counts toward the unreadable bound,
    which only a turning reading starts over; a config change or a released fan starts the counts over.
- **Verdict `FailSafeState.PumpStopped`:** every controllable fan, the pump included, is written to full speed **every
  tick**, before any curve, manual value or fall-back. It is not a held fail-safe state, so a readable temperature does
  not release it, and it runs in the same tick as the temperature watchdog. It clears when every watched pump has
  turned for 5 ticks and 10 s, or when nothing is watched any more.
- **Latch:** a recovery **latches** the pumps that stood (`PumpMonitor.Latched`, `IpcSnapshot.LatchedPumps`): the
  other fans go back to their curves, the pump stays at full speed every tick (reported `FailSafe`), ahead of its curve
  or a manual value - which may be what stalled it - until
  - the user acknowledges it (`acknowledgePumpStop`),
  - a config change is applied that keeps the pump's watched speed sensor (one that removes or replaces it keeps the
    latch: back on its curve, a new standstill might go unseen), or
  - the pump is unmarked;

  a calibration the user starts on it takes it over. A new standstill latches it again, also after an acknowledgement
  or change during the hold; the latch is not kept across a daemon restart, and a pump the loop cannot write is not
  reported as held. A dry run only reports it.
- **Held channels:** the guard also passes the pump ids to the backend (`IHeldChannels.SetHeldChannels`). A held
  channel is skipped by the backend's own `RestoreDefaults`, by the restore in `Dispose` (so by the CLI `restore`
  behind `ExecStopPost=`, which sets the ids from the config) and by the roll-back after a failed write - it keeps the
  last value written (manual), a held channel the instance never wrote is not touched.
  - If a manual write to a held channel fails part-way, the roll-back tries manual at full speed (never auto) and the
    error is still thrown; if that fails too the channel stays manual on whatever the register holds until the next
    write.
  - In a mode group (§6.3, dell_smm) a held member keeps the group manual on every path, also when another member
    takes no full speed - every other member then goes to full speed.
  - On Windows the LHM computer is also not closed while a held channel has been written: `Computer.Close()` (§6.4)
    would undo the pump's 100 %. On an IT87XX with a Gigabyte EC controller LHM gives the EC its control back only
    once every channel is restored - a held pump keeps it off after LinFan ends (unverified).
  - After a crashed predecessor (untrusted defaults) every held channel, written by this instance or not, is put on
    manual 100 %.
- **Known gaps:** a backend that does not implement `IHeldChannels` still hands the pump to firmware auto on dispose;
  a direct `SetMode(Auto)` on the raw backend is not intercepted (the guard turns it into full speed); without a
  readable config there is no pump set (neither floor nor watch).

### 7.5 Silent stop

- **What it does** (`FanConfig.StopAtZero`, `SilentStop`): a curve value of exactly 0 % in its leading 0 % zone -
  below the first point above 0 % - stops the fan at `FanCalibration.StopPwm` instead of holding it at its minimum
  (reported `FanControlState.Stopped`). A curve that falls back to 0 % when hot never stops a fan, and neither does one
  without a point above 0 %. A dry run reports a stop and writes nothing, kicks included.
- **Eligibility:** only where every check passes (`SilentStop.IsEligible`, null-safe, any doubt = no):
  - the switch is on;
  - the channel is no pump (its entry or the loop's pump set);
  - the calibration recorded stop evidence below a measured start point (`StopPwm < StartPwm`, `StartPwm` neither 0
    nor `NoSafeStart`, `MinRpm > 0`);
  - the fan's speed is read from the sensor the calibration measured with.

  The evidence is recorded only by the calibration, only where the fan stood for the whole standstill time at the
  ramp's first PWM and still read standing at the first sample - never derived from the quiet PWM or a standing sample
  afterwards; pumps, older calibrations and imports without it have none. An import may bring the evidence of another
  machine's fan along with its calibration (accepted: the speed sensor must match, and every restart is checked). An
  ineligible fan keeps the flag and runs as without it. While the evidence holds, a curve that does not stop the fan
  drives it at its start point at least (`SilentStop.Floor`, in `ClampToFan`; the pump floor is untouched).
- **Two thresholds:** a stopped fan starts as soon as the curve rises above 0 %; a running one stops only once the curve
  would still be at 0 % `HysteresisC` warmer - with one threshold for both, a temperature resting on the zone's edge
  stopped and kicked the fan every 90 s. The ordinary band (around the last applied temperature) plays no part in
  either. From a state the loop does not know, 0 % alone decides. The price: with a wide hysteresis, or an edge close to
  the room's temperature, a fan that once started may keep running at its floor; with a hysteresis of 0 only
  `MinRunTime` separates the starts.
- **Kick:** leaving a stop is always a **kick** (the curve's value where that is higher), and so is, on an eligible fan,
  the first write below the kick after a state the loop does not know (no setpoint: an owner's release, the fail-safe, a
  manual value, a hand-back, hardware that came back, a restore of every fan; firmware zero-RPM may have stopped it).
  - A fan the silent stop stopped or kicked and has not seen turn since stays marked through all of these and through
    any config change: its next write that does not stop it is a kick, eligible or not, checked with the speed sensor
    it has now (without one it only runs its time); one whose restart failed before goes straight back to full speed
    until it turns.
  - The kick is the first sample of the series at least 32 above the start point at which the fan turned clearly faster
    than at its slowest (else start + 64, at most 255): on a driver with a few fixed levels a higher PWM can still be
    the start's level (dell_smm rounds to the closest of levels 128 apart), the speed tells the next one - and where
    even that fails, the check and the full speed after it start the fan. It may lie above `MaxPwm` while it lasts.
  - It is held for `SilentStop.KickTime` (8 s, the calibration's spin-up time) across ticks, never by waiting in the
    tick, then until the speed sensor shows the fan turning; a curve that asks for more meanwhile gets it, a pump is
    written every tick as always, and no hysteresis keeps the kick.
- **Restart check:** a fan that shows no turn for 3 ticks and 4 s after that (unreadable and glitching reads count as
  standing) failed to restart: full speed until it turns, and its silent stop is off until something it depends on
  changes (a recalibration, the switch, the speed sensor; an ordinary save or a restore keeps it off, a restart of the
  service forgets it, and the fan is tried and checked again) - reported (`IpcFan.SilentStop` = `RestartFailed`) and
  warned once in the log.
  - A kick is checked with the speed sensor the fan has now (else the one it started with), so a sensor corrected while
    the switch is off also ends the full speed after a failed restart.
  - The full speed for a fan whose restart failed before and that may still stand (after a restore, a recalibration, an
    owner's release) reports `Starting` until its own check fails, then `RestartFailed`; a failed restart the loop still
    remembers is reported as `RestartFailed` whatever the fan does.
  - After a restart the fan runs at least `SilentStop.MinRunTime` (60 s) before it may stop again; that only delays a
    stop, for a temperature that swings across both thresholds.
- **Config change** (`ControlLoop.ConfigChanged`; not a restore, which is `ResetFilters`): it touches no fan, so each
  fan the curve drove carries its silent stop over to its first curve step after it - a stop, a kick and its check, the
  full speed after a failed restart, the run after a restart - where nothing it depends on changed (the switch, the
  pump marking, the calibration's stop, start, kick and speed sensor, the speed sensor in use).
  - Such a fan gets no kick of its own, a running one none at all.
  - Where something changed, the marked fan above is kicked.
  - The band around the last applied temperature starts over either way - not whether the fan runs or stands: a running
    one still stops only `HysteresisC` below the (new) edge - and a curve whose source is unreadable hands the fan back as before.
- **Partial source loss:** while some of a curve's sources give no value, it stops none of its fans (§7.3).
- **Residual risk:** a daemon whose loop hangs leaves a stopped fan standing - no tick writes it and no watchdog runs.
  On Linux `WatchdogSec=` restarts it (`ExecStopPost=` restores the fans first). On Windows the service's
  `LoopHangWatchdog` does it itself (§7.6), but only from the loop's start on - a hang while the backend is created or
  in the start restore is not covered. A loop hung inside the LHM backend's lock also blocks the watchdog's restore:
  there the fans reach a safe state only through the successor's 100 % (§6.4), roughly 30 + 5 + 3 s after the hang. On
  macOS nothing does yet (no launchd service); a hand-started `run` and a dry run have no watchdog either.

### 7.6 Daemon lifecycle

- **Clean shutdown:** a clean shutdown calls `RestoreDefaults()` → hardware auto restored. SIGTERM, SIGINT, SIGQUIT
  and SIGHUP all stop the daemon that way, also one started by hand or detached (the host's systemd lifetime alone
  would handle only SIGTERM).
  - On Windows closing the console window (CTRL_CLOSE, reported as SIGHUP) ends the process the moment the handler
    returns, at the latest after 5 s. So the handlers of a hand-started `run` and of the CLI wait up to 4 s for the
    shutdown - restore and marker removal included - to finish (`ConsoleCloseHold`); the restore itself never runs on
    the handler thread.
  - **Windows shutdown or restart:** the service's lifetime (`SystemPowerServiceLifetime`) passes
    `SERVICE_CONTROL_SHUTDOWN` - and only that, not a Stop-Service - on to the backend (`ISystemPowerNotice`) before
    the host stops, and logs it. The stop and the restore run as always; the backend only skips the full-speed write
    before `SetDefault()` (§6.4) on firmware-auto channels. A throwing `SetDefault()`, a flag left on software, untrusted
    defaults, written channels without a working hand-back and held pumps keep their full speed. Stop-Service,
    Restart-Service, updates and, outside a shutdown, the hang watchdog keep the write. Residual risk: a hand-back the chip silently ignores
    leaves the last written value - 0 for a silently stopped fan - until the board's POST on the next start or restart
    resets it (shown on one board so far). Not handing back at all at shutdown (the service declines
    the shutdown control) is still open and depends on that POST reset.
- **Sleep and hibernation:** the chips may lose their power, so after a wake-up nobody knows what the fans do. The daemon
  then starts over like at its own start (`ControlLoopService.StartOverAfterSleep`), at the beginning of the loop's next
  pass - no time is waited for, and a failure costs only itself.
  - **Detection** (`IResumeDetection`, asked every pass, not while the hardware gate is stalled): Linux compares
    `CLOCK_BOOTTIME`, which counts a suspend, with `CLOCK_MONOTONIC`, which does not (`LinuxSleepClock`) - no logind, no
    D-Bus; a suspend the kernel does not count (some virtual machines) goes unnoticed. Windows: the service lifetime
    passes `ResumeAutomatic`/`ResumeCritical` of `SERVICE_CONTROL_POWEREVENT` on to the backend
    (`ISystemPowerNotice.SystemResumed`); a daemon started by hand gets no such event. macOS: not detected.
  - **Order:** a rescan at once, whatever is left of its interval - `hwmonN` directories may have changed places, and a
    write must not reach another chip's fan; a rescan that fails is tried again every pass -, then the restore (§7.4 for pumps), then the tick. A running calibration,
    identification or coupling is canceled, manual values are dropped, hysteresis and smoothing start over.
  - **Curves** take over from a source that reads; until then a fan stays on hardware auto (full speed without an auto
    mode). The blind watchdog counts as always: three ticks, no tolerance, and a sensor near the limit before the sleep
    is still remembered.
  - **Results across the sleep** are dropped: once `RunGate.Cancel` returned, the canceled run publishes nothing more
    (`TryPublish`), and a calibration or measured coupling already waiting to be saved is discarded and logged - not a
    speed sensor the user chose. `linfan calibrate` discards its series the same way (Linux). On Windows a measurement
    that ends and is saved between the wake-up and the event a moment later is not caught; on Linux only one that ends in
    the very pass the system fell asleep in.
  - **A channel the restore did not reach** is tried again: one without a config entry like a fan that appeared (§6.8; not
    while it is calibrated or has a manual value),
    one with an entry by the loop (`ControlLoop.ResumedFromSleep`) until auto or full speed went through once. These do
    not count as driven, so they do not arm the blind watchdog. Not `ChannelAppeared` for every channel, which would.
    Full speed on a never written channel without an auto mode only where the backend asks for it
    (`ResumedStateUnknown`: Linux yes; Windows leaves such a USB channel to its controller, as at the start).
  - **LHM's memory (Windows):** LHM passes a write on only if its mode or value changes, but the chip lost both. After a
    resume the next software write of every channel is preceded by a neighbouring value (100 %, or 99 %), until one went
    through; a channel LHM believes at 100 % is written as well.
- **systemd:** the unit's `ExecStopPost=` runs the CLI `restore` after every stop, a crash or kill included; the daemon
  reports `WATCHDOG=1` after every tick whose watchdog ran, so `WatchdogSec=` restarts a daemon whose loop hangs.
- **Stop during the start:** the host runs all of `ExecuteAsync` in the background, so a stop right after the start can
  overlap the setup.
  - `StopAsync` first latches manual writes (`IManualWriteLatch`), so no manual write starts after it.
  - The setup reads the pump set from the config file before it claims the endpoint, so no restore hands a pump to
    firmware auto (unless that file cannot be read).
  - The last write is a restore of the setup's own (its `finally`) or, if the setup outlives the stop, the unit's
    `ExecStopPost=` restore.
- **Exit codes:** a daemon whose start fails (an unusable IPC endpoint, say) or whose loop ends with an error that no
  stop caused exits with code 1 (`ControlLoopService.Failed`; the Windows service reports it as its exit code), so
  `Restart=on-failure` and the Windows failure actions start it again. A stop that was asked for exits with 0. The
  Windows service's hang watchdog ends the process with exit code 5 (`DaemonHost.LoopHangExitCode`) through
  `TerminateProcess`, not the host's shutdown path: the service manager sees it end unexpectedly and restarts it.
- **Hang watchdog (Windows service only):** `LoopHangWatchdog` is not registered for a hand-started `run` and never
  armed in a dry run.
  - It arms with a beat right before the loop's first pass, after the start restore, so a first pass that writes a
    silent stop and then hangs is watched too.
  - The loop beats once per pass, also after a failed tick whose fail-safe restore went through (unlike systemd's
    `WATCHDOG=1`) - not after one whose restore threw as well: such a pass did not reach the safe state, and a loop that
    keeps failing like that is restarted.
  - A stop disarms it only after its immediate restore and the bounded coordinator waits, just before the host stops
    the loop: the loop keeps passing meanwhile, so a slow stop does not trip it, while a stop whose restore is stuck
    behind a loop hung already (the LHM backend's lock) still ends the process. The end-of-loop and final restores run
    after the disarm. A loop that ends on its own (an error) disarms only after its end-of-loop restore: it beats no
    more, so a restore that hangs there still trips the watchdog, one that is only slow finishes well within the 30 s.
  - It runs on a thread of its own and counts only time it ran itself: a gap above 5 s (sleep, hibernation, a paused VM,
    a debugger) starts the 30 s over.
  - After 30 s without a pass: manual writes latched, `RestoreDefaults` and `Dispose` on a thread of their own (5 s
    budget), then the process ends. A loop hung inside the LHM backend's lock blocks that restore: the process still
    ends after 5 s, and the crash marker it leaves makes the successor hand channels back at full speed (§6.4).
  - It logs on threads of its own, never waited for beyond 200 ms in all: a critical line when it fires ("restoring the
    fans, then ending the process"), before the restore, and one more if the restore does not finish within the 5 s
    ("ending anyway") or throws.
- **Endpoint held by another daemon:** a daemon whose Unix socket another daemon holds touches no fan either, not even
  the start restore, and exits with code 3: the fans are the other's.
  - It claims the endpoint before anything else for that reason - an exclusive lock next to the socket (Linux), then a
    probe that must receive a snapshot - a new connection always gets the next tick, a tray pause applies only to the
    connection that asked for it.
  - If the other daemon holds the endpoint but sends nothing (stopped, stuck), the fans go to hardware auto first
    (pumps to full speed).
  - A root daemon always uses the system socket (`XDG_RUNTIME_DIR` does not count for root), so two root daemons cannot
    miss each other.
  - The units skip their `ExecStopPost=` restore and the restart for exit code 3 and keep `/run/linfan` on stop.
  - Restores of a daemon wait until the endpoint is settled as its own.
- **Windows named pipe:** the pipe's first instance is taken in `Listen`.
  - If the name is taken, it is retried for 3 s (a restart can overlap the old process's shutdown). Then a probe client
    (cancellable with the host's token) checks the pipe's owner (SYSTEM, administrators or this account) and waits for
    a snapshot - the same outcome as on a Unix socket.
  - A holder with another owner is a squatter, not a daemon: it does not suppress the start restore, and the accept
    loop retries until the name is free.
  - Later, the accept loop joins an existing pipe only if this transport held the name before and no listener answers
    on it (a daemon always keeps one listening).
- **Windows service next to a hand-started daemon:** the Windows **service** does not end with exit 3 next to such a
  daemon (one started by hand): the service manager would restart it every few seconds. It waits instead
  (`EndpointHolderWait`), touching no fan.
  - It waits on the holder's process - its handle opened while the probe's connection proved it alive - and probes
    again every 30 s (every 5 s if there is no process to wait on).
  - A holder that turns silent gets one hardware-auto restore per episode.
  - Gone takes positive proof: a probe that finds nothing while that process still runs means keep waiting (three such
    rounds count as silent), the first probe included - the process named when the holder was seen is the reference
    then; without a process, three empty probes in a row; a probe that throws counts as one that found nothing (no
    restart loop).
  - Should the probe in `Listen` itself fail, the holder counts as a serving daemon - nothing is restored next to it.
  - Once the holder is gone - its process ended, and the name is free or a squatter's - the service restores once (the
    fans are nobody's until it is back), releases the hardware right away - its crash marker must be gone before the
    successor starts - and stops the host with exit code 4. `Install-LinFan.ps1` sets `failureflag 1`, so that
    non-zero `SERVICE_STOPPED` triggers the failure actions and a fresh process starts 3 s later. It must be a fresh
    process because the hardware library was opened, and its catalog built, while the other daemon held the driver.
  - A stop while waiting ends with exit code 0 and touches no fan.

### 7.7 CLI and dry run

- The CLI's `set`, `calibrate` and `init` refuse (exit 3) while a daemon holds any endpoint a client would try -
  serving or stuck, on Windows whoever owns the pipe - before any backend exists. Next to it `set`/`calibrate` would
  fight its loop, and both restore every fan when they end; `init` would replace the config the daemon owns.
  - A `calibrate` that ran but discarded its measurement (the speed did not follow the PWM) ends with exit 4.
  - `auto` and `restore` stay: they only move fans toward the safe state (next to a daemon only until its next write).
    `auto` on a fan without a reachable auto sets that fan to full speed (exit 0); only if that fails too does it
    restore every channel (exit 1).
  - Either way the backend's `Dispose` restores every channel when a process that wrote one ends.
- A **dry run** (no root) touches no fan at all: no restore, no calibration, identification or coupling - such an
  instance must not act on the fans of a live daemon. The GUI does not offer those (nor manual control) in a dry
  run and names the reason, as it does while the daemon is offline or busy with another device action - and a
  calibration of a fan with no speed sensor to measure with (`IpcFan.Tachometer` empty or not detected), which the
  daemon refuses as well; with a daemon that reports no version that is not known, and it stays offered.

### 7.8 What the snapshot reports

- **Control state:** each snapshot reports what the last tick really did. The GUI shows these as they are instead of
  inferring them from the config.
  - The fail-safe state as the watchdog saw it (`FailSafeState`: none / over-temperature / blind / pump stopped /
    error - the tick itself failed).
  - Per fan, who controlled it (`FanControlState`: curve, holding its last value because no curve source is readable,
    stopped by the curve (silent stop), manual, calibration / identify / coupling and the fans those throttle,
    hardware auto, full speed in place of hardware auto, fail-safe, failed write, not controllable).
  - Per fan, which speed sensor its RPM comes from (`IpcFan.Tachometer`), next to the backend's pairing whether it
    counts or not (`IpcFan.PairedTachometer`).
  - Per fan, whether its output went away while the daemon ran (`IpcFan.Gone`, §6.8): `null` from a daemon that predates
    the field; Windows and macOS never report it.
  - Per fan, whether its header drives it by voltage or by PWM (`IpcFan.OutputMode`, by name): Linux only, read from
    `pwmN_mode` (`IFanOutputModes`; hwmon ABI: 0 = DC, 1 = PWM) and never written - a BIOS setting, and the wrong mode can
    leave a fan standing or stuck at full speed. No file, an unreadable one or another value: `null`, not known.
- **Read-only reason and config load:** it also says why a read-only fan is read-only (`FanReadOnlyReason`: no write
  access / driver lock / no control interface), and - until the next saved change or a reload - why the daemon runs
  without the configuration it found at start (`ConfigLoadProblem`: not loaded, the next change overwrites it / set
  aside, with the new path). An unusable file is moved to `config.json.invalid…` and the daemon starts fresh, fans on
  hardware auto.
- **Two reports never change what is written:**
  - **Hardware changes** (`IpcSnapshot.HardwareChanges`): a device whose fingerprint differs from the one its entries
    recorded (replaced - in practice a graphics card, an NVMe drive, a Wi-Fi card), and entries whose hardware is not
    detected (missing; never reported in a dry run, which may see less). A replaced fan keeps running on its old
    calibration, start point and curve until the user decides: `acceptHardware` records the new device (optionally
    resetting the sensors' own names), `forgetHardware` drops the entries and hands a fan that is still present to
    hardware auto - refused while a calibration, identification or coupling runs on one of them.
  - **Calibration plausibility** (`IpcFan.CalibrationMismatch`): a fan on its curve or a manual value whose speed at a
    steady PWM stays off what its calibration predicts for a minute - it stands although it should turn (also at its
    start point), runs slower or faster; and, reported at once whatever drives the fan, a calibration measured with
    another speed sensor than the fan uses now. Below the third turning sample from its start point on a speed that
    merely differs is not judged against the interpolated one: that is where a start boost and spin-up distort a
    measurement most. There only a standing fan counts, or one faster than 1.3 × the fastest sample up to that third one
    and 300 RPM above the interpolated speed; no start boost explains that, but a fan stuck at full speed (a lost PWM
    signal) does. A tach glitch (§7.4) counts as no reading and leaves a pending stall as it is. Only this check can
    notice a case fan swapped on the same header; a fingerprint cannot.
    - A header that drives the fan in another mode (DC / PWM) than its calibration was measured in is reported at once
      too, but only while it lasts, and in place of a speed that differs - the mode explains it; a standing fan stays one.
      A mode not known on either side is not compared.

  Both run in their own guard outside the tick and read nothing the snapshot has not read already: an error there
  costs the report, never the tick.

### 7.9 Calibration

- **Reading a step:** the calibration reads each ramp step's speed after the settle time and then every second
  (`StabilizeInterval`) until it is steady over 4 s (`SteadyTime`), at most `MaxStabilizeTime` (20 s), so neither a
  start boost nor a fan still on its way is stored as the fan's speed (a pump is read once, after the settle time).
  Steady: the last two reads agree, and the averages of the window's two halves differ by at most three quarters of the
  tolerance - averages, so a tach that jitters by a few percent settles too.
  - Two reads in a row are not enough: a slow fan changes by less than the tolerance (25 RPM or 3 %) from one to the
    next (live on an NCT6776: 9-21 s to its final speed, stored up to 28 % too low), and it87 and nct6775 hand out the
    same cached speed for 1.5 s.
  - A 0 at a step above one that turned, after a standstill wait the fan did not stand through, is read once more with
    the same bounded read instead of being stored (live: 842, 0, 1390 RPM on three steps).
  - A step or probe that started the fan from standstill is read only after `SpinUpTime` (8 s): at a low PWM a fan
    spins up slowly (217 RPM after 3 s, about 550 running). A fan that still read standing at the settle time and turns
    a read later gets the spin-up time's part after the settle time (6 s) from that read on.
- **Standstill:** a fan counts as stopped only after it read standing for `StandstillTime` (10 s) in a row: a tach reads
  0 below its lowest measurable speed while the rotor still coasts (5-10 s on a Nuvoton chip), and the next step would
  catch it at a PWM that does not start it. That holds for the run-out at 0, for the quiet probe that stops the fan and
  for a ramp step where a turning fan stops; a turning read ends the wait.
- **Run-out:** the run-out goes on to the probes once three turning reads 2 s apart, the first 2 s after the write,
  agree and have fallen from the first to the last by less than half the tolerance (a fan that spins up at a duty of 0
  is caught that way, also one that stood at first; a rotor coasting from a mid speed reads within the tolerance right
  after the write), and stops after `RunOutTime` (30 s) at the latest.
- **Quiet probes:** some fans run fast at a duty of 0 and stand a little above it. A fan that still turns steadily after
  the run-out at 0 is tried at PWM 3, 5, 8 and 13, and the ramp starts at the first that stops it (else the one that
  runs it clearly slowest, else 0 - a hardware floor).
  - At the one that runs it slowest the fan first runs out like at 0: it may hold that PWM only while it turns and slow
    down to a stall, and ramped from it turning it would read as starting there.
  - A fan whose speed at 0 never settles is not probed. It may hold low PWMs only while it turns as well, so unless it
    stands somewhere on the ramp it gets no start point either.
  - If it stands neither there nor anywhere on the ramp, no PWM was seen to start it from standstill: it gets no start
    point (`NoSafeStart`, its minimum PWM stays as it was) and the daemon logs a warning.
  - A series that never stood but turned clearly faster at its first step than further up takes its slowest step as
    the start point, not the first.
- **Ramp and start search:** the ramp runs in steps of 32 and ends at 255 (`RampValues`; steps of 32 alone stop at
  224). Once a step starts the fan after one where it stood, the fan is stopped again at the ramp's first PWM (it must
  stand for `StandstillTime`) and the gap is probed upwards in steps of 8 (`StartSearchStep`, about 3 %), each from
  standstill.
  - A probe starts the fan only with a speed that settled, and counts only once it started it twice, stopped again in
    between (a probe can catch a rotor still coasting below the tach's range, or a start right on the edge); one that
    turned without counting is stored as standing, and the fan is stopped again before the next.
  - The start point is that probe plus one search step of margin, at most the ramp step - so the series holds PWMs off
    the ramp's grid, and the start point need not be one of its samples.
  - A fan that does not stand again ends the search with the ramp's start; afterwards the ramp goes on from the step
    that started it.
- **Manual value:** a calibration on a fan ends that fan's manual value (`ControlLoopService.SuspendForCalibration`:
  suspend first, then `ControlLoop.ClearManualOverride`) - otherwise the loop would write the old value over the curve
  just measured. Once the calibration hands the fan back, it runs on its curve, or is handed back like a fan without a
  curve (hardware auto; a pump at full speed). While its calibration runs, a manual value for that fan is refused
  (`SetManualPwm`, checked under the lock the calibration starts in). Fail-safe and pump hold take precedence as
  everywhere. Identification and coupling keep a manual value and return the fan to it. The overview and the settings
  follow the snapshot.
- **Log and progress:** each step, probe and run-out is logged (a step that never settled and a run-out that ran out of
  time as warnings), and the GUI's progress follows the ramp and the quiet probes only; while the search runs, the GUI
  names it (`IpcCalibration.SearchingStart`, set when the search begins, cleared by the next measured step) instead of
  the step it left behind.
- The ramp's first PWM (`CalibrationService.QuietPwm`) is what the coupling and the identification throttle the fan to
  instead of 0.
- **Result checks:** a series that turns but moves less than 150 RPM over the whole ramp (another fan's sensor, a
  channel that does not drive the fan) is discarded (`CalibrationFailReason.NoSpeedResponse`); one whose speed falls
  while the PWM rises is stored, and the GUI says so (`IpcCalibration.Irregular`).

---

## 8. Dependency rules (forbidden)

- ❌ View → Model **directly** (always via the controller).
- ❌ `LinFan.Core` → Avalonia / IPC / a concrete hardware implementation.
- ❌ `LinFan.App` → `LinFan.Hardware.*` **directly** (only the daemon loads backends).
- ❌ `#if <OS>` in `Core` or `App` - platform **hardware** access belongs exclusively in `Hardware.*`.
  Pure platform *presentation or infrastructure* details with no domain meaning (window decoration, config
  paths, the IPC transport, the single-instance endpoint, the update installer's signature and uninstall-key checks) may
  live in `App`/`Core` when they are selected by a **runtime** check
  (`OperatingSystem.IsWindows()` …), so the same binary stays correct everywhere. Moving them into
  `Hardware.*` would be worse: it would force an `App` → `Hardware.*` reference, which is forbidden above.
- ❌ Hardware/domain logic in view code-behind.
- ❌ Blocking hardware/IPC calls on the UI thread.
- ❌ A privileged step started by the GUI - except the two in §2 (`load-driver` through `pkexec`, system setup only;
  the verified update setup on Windows, which elevates itself).

---

## 9. Project structure

```
linfan/
├─ src/
│  ├─ LinFan.Core/              # MODEL: domain, services, abstractions
│  │  ├─ Models/                #   AppConfig, SensorConfig, FanConfig, CurveConfig, Profile (records)
│  │  ├─ Services/              #   CalibrationService, CurveEngine, JsonConfigStore, ControlLoop
│  │  └─ Abstractions/          #   ISensorBackend, IFanController, IConfigStore
│  ├─ LinFan.Hardware.Linux/    # MODEL/infra: sysfs/hwmon backend
│  ├─ LinFan.Hardware.Windows/  # MODEL/infra: LibreHardwareMonitorLib backend
│  ├─ LinFan.Hardware.Mac/      # MODEL/infra: IOKit/SMC backend
│  ├─ LinFan.Daemon/            # host: BackgroundService + IPC server (privileged)
│  ├─ LinFan.Ipc/               # IPC contracts (DTOs/commands), shared by app & daemon
│  ├─ Shared/                   # source files compiled into app & daemon (Core ↔ IPC curve mapping)
│  └─ LinFan.App/               # VIEW + CONTROLLER (Avalonia GUI)
│     ├─ Views/                 #   VIEW: .axaml + minimal code-behind, MainWindowHost
│     ├─ Controllers/           #   CONTROLLER: presentation logic, DataContext
│     ├─ Controls/              #   reusable controls (e.g. the curve editor)
│     └─ Services/              #   IPC client to the daemon (ILiveMonitor) + app services
└─ tests/                       # Core, Hardware, Ipc, Daemon, App + a hardware conformance suite
                                #   + EndToEnd: GUI and daemon over the real IPC transport, fake hardware
```

---

## 10. Data model (sketch)

```
SensorConfig { sensorId, name(custom), group(name, case-insensitive), hidden(display only), device(daemon-owned) }
FanConfig    { fanId, name(custom), rpmSource(own coupling → wins over the backend's tach pairing),
               minPwm, maxPwm(≥ calibrated start point; without one 0 = no cap),
               calibration(start point, RPM range, samples PWM→RPM, tachometer, stopPwm(standstill seen, null = none),
                           revision(0 = before revisions), outputMode(dc|pwm, null = not known)), assignedCurveId, location,
               isPump(≥ 30 % floor, never firmware auto, watched via its speed sensor),
               stopAtZero(silent stop at 0 % where eligible; floor ≥ calibrated start point),
               hidden(not controlled by LinFan → firmware; read-only: only hidden), device(daemon-owned) }
CurveConfig  { id, name, enabled, sourceSensorId, sourceSensorIds[], aggregation(max|avg), points[(temp,percent)],
               hysteresisC, smoothingSeconds, interpolationMode(linear|spline|step) }
Profile      { id, name, curves[], assignments[(fanId, curveId)] }   // optional, multiple setups
AppConfig    { schemaVersion, pollIntervalMs, failSafeTempC, plausibilityTrace, sensors[], sensorGroups[], fans[],
               caseType(tower|server|open|laptop), curves[], profiles[], activeProfileId, onboardingCompleted }
```

One speed sensor, one fan (`FanTachometers`): a sensor a fan is coupled to (`RpmSource`) is no other fan's pairing - that
fan then has none, and calibration refuses it rather than measure another fan. The sanitizer keeps a sensor coupled to
several fans with the first; a measured coupling takes the sensor over, one assigned by hand is refused. Calibration
measures only with a detected sensor, after letting the fan run out at PWM 0 (a fan still turning there is probed for a quiet PWM to ramp from, see §7). A fan whose pairing another fan took names
that fan in the GUI ("None - fan1 is coupled to Front"); a sensor picked by hand that the daemon does not take goes back
to the daemon's value after a few ticks.

`calibration.revision` is `CalibrationService.CurrentRevision` at the time of measuring (1: the stop evidence is
recorded). It never changes how a fan is driven; the daemon reports its own value (`IpcSnapshot.CalibrationRevision`), and
the GUI may suggest a recalibration where `Calibration.Revision` lies below it - never against the GUI's own constant, which
a newer GUI next to an older daemon could never satisfy (`null` = an older daemon: no hint).
`stopAtZero`, `stopPwm`, `revision` and `outputMode` are additive: an older file reads them as off, none, 0 and not known
(no migration).

`plausibilityTrace` (bool, off by default) is a daemon-owned diagnostic like `failSafeTempC`: it is set by editing the file
(then `reload` or a restart) or by `setPlausibilityTrace`, which the GUI offers in development builds only (Settings ›
Diagnostics; the snapshot reports the state, `IpcSnapshot.PlausibilityTrace`), and no GUI save, import or reset changes it. With it on, every steady reading the
calibration check compares (speed against what the calibration gives for the PWM, ratio, the tick's verdict and the
finding it made lasting) goes to `plausibility.log` next to the daemon's log - a line per fan on each change of verdict
and otherwise once a minute, capped like the log (1 MB plus one rolled file, owner-only). The readings never enter the snapshot,
the live log stream or the journal; the trace exists to tune the check's tolerances against real fans over a long time.
A daemon without a log folder cannot trace: it refuses `setPlausibilityTrace` and reports the switch as `null`, and the
GUI does not offer it in a dry run, which compares no speeds.

`Name(custom)` is the user's own name; empty means the hardware label applies (the snapshot carries it next to the
resolved name, `IpcSensor.Label`). The daemon clears a name that is just the current label (`OwnNames`) - saved as a
name, a label stays when the hardware behind the id changes. The GUI saves a fan without an own name as "Fan N".
A save keeps the entries of sensors and fans the GUI does not send (not detected right now); apart from an import or a
reset, only `forgetHardware` removes them. The editor writes a curve's sources back also where it has no sensor for them (not detected
right now), in the order it loaded them.

`device` records the hardware an entry was set up with; it never crosses IPC. The daemon fills it in for a detected
entry without one (the first start after an update, a new entry) and when a calibration that found a start point
measured the fan. An entry whose recorded fingerprint differs from the current one stays as it is - that is the
replaced device the snapshot reports. A calibration keeps its samples and the speed sensor it measured with
(`tachometer`); both travel with an export, and the plausibility check compares against them.

`hidden` (since schema 4) means LinFan leaves the fan alone. A controllable one is driven by no curve, whatever its
profile assigns - the loop hands it to the firmware like a fan without a curve; a manual value (the case diagram's nudge)
still wins while it lasts. It still moves air, so the airflow analysis counts it in the balance and the case notices,
but proposes no curve for it - unless its `location` is `NotConnected` (an empty header): such an output stays out of
the analysis, its notices and proposals, whatever its flags. The loop never reads `location`; the assistant's automatic
`NotConnected` mark rests on evidence of one GUI session only (`EmptyFanHeaders`: driven without any turn) and is a
visible, undoable suggestion. A read-only one is only hidden and stays out of the analysis. A pump is never left alone
(the sanitizer clears the flag; the loop ignores it on a pump). Before schema 4 the flag was display only: the daemon
lifts an older file at start and on `reload` (`SchemaMigration`), the GUI an older backup before its import - a hidden
fan that any profile gives a curve is shown again, one without stays hidden.

A fan a profile does not list has no curve in that profile - the editor shows it so and writes the entry down with the
next save; entries for fans not detected right now stay as they are.

`caseType` decides which case positions a fan can have (a server: front, rear and its fan wall; a laptop: every edge but
the front, and of the components only CPU and GPU - no radiator, PSU or motherboard; an open bench: none) and whether
the airflow analysis draws a pressure balance (not on an open bench or a laptop) - display and analysis only, the
control loop never reads it or a fan's `location`. A fan at a position its case type lacks keeps its role curve and
stays out of the balance.

The setup assistant asks for the case type on its welcome page. A first run (the assistant never finished or skipped,
the type still the default tower) starts from the firmware's chassis type: on Linux the daemon reads
`/sys/class/dmi/id/chassis_type` once at start and sends it as `IpcSnapshot.SuggestedCaseType` (a name, `null` when
unclear or on other platforms) - a suggestion only, nothing on the fan side reads it. In a laptop the assistant shows
no schema and no balance; it asks what each fan cools - CPU (`CpuCooler`), GPU (`GpuCooler`) or both (`Other`, named
"CPU & GPU" in a laptop; any other position - none, a vent, one left from a tower run - reads and is saved as that) - and
every fan LinFan drives gets its role curve.

`sensorGroups[]` orders the sensor groups (display only) and may list groups no sensor is in. A group's identity is
its name - the one `Sensor.Group` carries, compared case-insensitively - so a group that sensors use but the list
lacks still exists.

Config path (`JsonConfigStore.DefaultPath`): `LINFAN_CONFIG` wins - the Linux unit sets `/etc/linfan/config.json`.
Otherwise Windows uses the machine-wide `%ProgramData%\linfan\config.json` (the SYSTEM service and the user's GUI read
the same file), Linux and macOS `SpecialFolder.ApplicationData/linfan/config.json` (a daemon started by hand). The
GUI's own settings (`ui.json`) and error log are per user under `SpecialFolder.ApplicationData/linfan/`.
