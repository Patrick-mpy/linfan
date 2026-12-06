# GUI simulator

Drives the **real** LinFan GUI - `MainWindow`, `MainController`, the real IPC client - against the **real** daemon loop
(`ControlLoopService`) running on **fake** hardware, in one process. An AI agent (or a person) types commands, the
simulator clicks through Avalonia's real input pipeline and saves screenshots to look at. It replaces a good part of the
manual click-through before a release; what it cannot cover is listed at the end.

```sh
dotnet run --project tools/gui-sim -- --script tools/gui-sim/examples/smoke.txt --speed 5
dotnet run --project tools/gui-sim --                      # interactive: one command per line on stdin
dotnet run --project tools/gui-sim -- --window             # a real window to click with the mouse
```

Not part of `LinFan.sln`: the solution build, the tests and `dotnet format` of the solution leave it alone. Build and
format it explicitly (`dotnet build tools/gui-sim`, `dotnet format tools/gui-sim/GuiSim.csproj`).

## Safety model

The simulator never touches a real fan:

- **Hardware** is the daemon tests' `FakeHardware` (`tests/LinFan.Daemon.Tests/FakeHardware.cs`, linked as source)
  with `SimHardware` in front of it: every fan's speed follows its own PWM, firmware auto runs a fan at its auto PWM,
  and changes from the command thread reach the fake on the daemon's loop thread. No `BackendFactory`, no hardware
  backend, no `LinFan.Daemon.exe`.
- **IPC** runs on an endpoint of its own: a socket file in a fresh temp folder (Linux/macOS) or a named pipe with a
  random name (Windows). The GUI's client is built for exactly that endpoint (`new IpcClient(endpoint)`), never through
  `IpcEndpoint.ClientCandidates()` or `LINFAN_SOCKET` - on Windows that list ends at the installed service's
  `\\.\pipe\linfan`, and a click would move real fans.
- **Files** - config, GUI settings, window placement, GUI log, daemon log, plausibility trace - live in a fresh temp
  folder (the `# state` line). `LINFAN_CONFIG` and `LINFAN_LOG` point there for the whole process, so the daemon's config,
  its log and the service log the GUI asks for are the run's own (one store on a default path is left, unused - see
  [Limits](#limits)). The folder is deleted after a clean run and kept after a failed one.
- **The app's own start-up is skipped:** `App` is set up without a lifetime, so no single-instance pipe, no tray, no
  autostart entry (`FakeAutostart`), no update check (switched off), no `pkexec` (a loader that loads nothing), no
  sensor-chip probing (`diagnoseSensorDrivers: () => null`).
- It is built for Windows and Linux (and macOS); nothing in the default path is platform-specific. So far it has run
  on Windows only.

## Time

`--speed N` (1-5, default 4) runs the daemon N ticks per second and its clock N times as fast: one tick is one
simulated second, as on a real machine. Everything the daemon times - the calibration check's 70 s, the settle delays of
calibration, identify and tach coupling, curve smoothing - takes that many ticks. The GUI polls once per tick and keeps
wall-clock time for its own timers (toasts, tooltips). `--speed 5` runs the 70-second calibration check in 14 s; one
fan's calibration in the assistant took under 200 ticks (under 40 s at `--speed 5`).

Why not faster: the IPC server drops a client that leaves 4 snapshots unread, so the GUI gets 4 ticks of slack - 4 s on
a real machine, 0.8 s at `--speed 5`. At `--speed 10` the server dropped the GUI in most runs, right after start or at
the first opening of Settings › Fans; at `--speed 5` nine runs (three in parallel) and an assistant calibration stayed
connected on one Windows machine. A drop fails the next command with `! gui-disconnected`; if `daemon.log` says
`stopped reading`, run with a lower `--speed`.

## Options

| Option | |
|---|---|
| `--headless` | Default. Renders off screen with real Skia and the Inter font; input and `shot` work. |
| `--window` | A real desktop window for a desktop-control agent's mouse. Input commands answer `error`; `tree`, `get`, `assert`, `shot` (the window only, no popups), `hw` and `ticks` still work. The run ends when the window is closed (or on `quit`), not when the commands run out. |
| `--scenario <name\|file.json>` | `desktop` (default) or `fresh`, or a JSON file. |
| `--print-scenario <name\|file>` | Prints the scenario as JSON - a start for a file of your own. |
| `--script <file>` | Runs the file's commands (`#` comments and blank lines skipped), echoing each as `> command`. |
| `--stdin` | Reads commands from stdin after the script. The default without `--script`. |
| `--keep-going` | A failing script command does not end the run. |
| `--out <dir>` | Where `shot` writes. Default `<temp>/linfan-gui-sim/<time>`. |
| `--speed <n>` | See [Time](#time). |

Exit code: 0 all commands passed, 1 a script command failed (or the start failed), 64 bad options.

## Protocol

One command per line, UTF-8 both ways. Each answer is any number of payload lines (two spaces in front), then exactly
**one** line that starts with `ok` or `error`. Something that happened between commands comes as a `! …` line before the
next answer and fails that command: `! gui-error …` (the GUI caught an exception and only showed a toast - a bug),
`! gui-unhandled …`, `! gui-disconnected …` (the GUI lost the in-process daemon, which never stops on its own),
`! daemon-failed …`. Lines starting with `#` are information (state folder, shot folder, endpoint). The first answer is
`ok ready scenario=… mode=… speed=… tick=…`.

Arguments split at blanks; `"double quotes"` keep blanks inside one argument.

## Selectors

| Selector | Finds |
|---|---|
| `#Name` | A control by its `Name` (`x:Name` in the XAML). Names inside a data template repeat per row - add `[n]`. |
| `@Id` | By `AutomationProperties.AutomationId`. |
| `text:Visible text` | A text block or text box with exactly this text, else containing it (case-insensitive). Clicking it clicks whatever is at its place - the button around it. |
| `tip:Tooltip` | A control by its tooltip or accessible name (exact, else containing) - icon buttons. |
| `Type` | By class name: `Button`, `ToggleSwitch`, `MenuFlyoutPresenter` … |
| `…[n]` | The n-th match (0-based). Without it: the first. |
| `A >> B` | B inside the first (or `[n]`th) match of A: `#FanLocationList >> #AdvancedToggle[2]`. |

Matches count over the visible controls of the target window (see `windows`): those in an open popup - menu, flyout,
tooltip - first, then in tree order. A control scrolled out of view counts (`tree` marks it `offscreen`); one in a
collapsed part, an unselected tab or a closed popup does not. `tree` prints a selector for every line, so there is no
need to count.

## Commands

**Window and looks**

| Command | |
|---|---|
| `size W H` | Sets the target window's size. Below its minimum the minimum is lowered first, as on a small screen. |
| `scale F` | Render scaling (headless only), e.g. `1.25`, `1.5`, `2`; windows opened later get it too. |
| `theme NAME [ACCENT]` | `System Light Dark Terminal HighContrast Blueprint Brutal Cockpit`; accents `Standard Indigo Violet Pink Orange Emerald Gray`. |
| `lang en\|de\|system` | GUI language, as the settings do it. |

**Input** (headless only: real pointer and key events with hit-testing, so a disabled control stays dead)

| Command | |
|---|---|
| `click SEL` / `doubleclick SEL` / `rightclick SEL` | Scrolls the target into view and clicks the middle of its visible part. Fails if something else is on top there (`Covered at … by …`) or a dialog blocks its window; says when the target was disabled. |
| `hover SEL` | Moves the pointer there. A tooltip needs `wait 1000` to show. |
| `drag SEL DX DY` | Presses at the middle, moves by DX/DY in 10 steps, releases - sliders, curve points, drag handles. |
| `scroll SEL N` | Mouse wheel over the target, N notches (negative = down). |
| `clickat X Y` | A click at window coordinates (`tree` prints bounds as `[x,y wxh]`). |
| `type TEXT` | Text into the focused control (click a text box first). |
| `key GESTURE` | `Escape`, `Enter`, `Tab`, `Shift+Tab`, `Ctrl+S`, `Down`, `PgDn`, `A` … to the target window. |

**Time**

| Command | |
|---|---|
| `ticks N` | Waits for N daemon ticks, then a GUI poll and a few frames - use it after every `hw` command and after anything the daemon must answer (a switch, a save). |
| `settle` | `ticks 1`. |
| `wait MS` | Wall-clock wait (tooltips, toasts, paced theme changes). |

**Looking**

| Command | |
|---|---|
| `shot NAME [WINDOW]` | Saves `NAME.png` of the target window (or `WINDOW`, see `windows`) as rendered - headless with every open menu, flyout and tooltip in it. Answers the path and pixel size. |
| `tree [SEL]` | The visible controls of the target window (or under SEL): type, `#Name`, `@Id`, text, `tip=`, `[x,y wxh]` or `offscreen`, `disabled`, state (`checked`, `on`, `value=…`, `selected`, `expanded`), and `-> selector`. Plain text inside a listed control is left out. |
| `get SEL PROP` | A property as text. |
| `assert SEL PROP VALUE` | Fails unless equal (case-insensitive; numbers numerically). `~VALUE` = contains, `!VALUE` = does not contain. Quote a selector with blanks. |

Properties for `get`/`assert`: `count` (matches - works with none), `text` (what the control reads, parts joined with
` | `), `enabled`, `visible` (on screen), `state`, or any public property by name (`IsChecked`, `Value`, `IsEnabled`,
`SelectedIndex` …).

**Windows**

| Command | |
|---|---|
| `windows` | The open windows, numbered: the main window, dialogs (the setup assistant, confirmations), with `--window` also popups. |
| `focus N\|TYPE\|main\|auto` | Picks the target window. `auto` (default): the last one opened that is still open. |
| `close [N\|TYPE]` | Closes a dialog as its own close button does - the setup assistant takes its skip path first; fails if the window stays open. `key Escape` closes a popup, `quit` ends the run. |
| `quit` | Ends the run. |

**Hardware** (`hw`; takes effect at the daemon's next tick - follow it with `ticks`)

| Command | |
|---|---|
| `hw` / `hw status` | Every fan's mode, PWM and speed, every temperature, as the fake has them. |
| `hw temp SENSOR C` | Sets a temperature. |
| `hw rpm FAN FACTOR` | The fan turns at FACTOR × its calibrated speed (0.5: a slower fan swapped in on the same header). |
| `hw unplug FAN [zero\|none]` | The speed sensor reads 0 (fan unplugged or stalled; default) or nothing at all. The output still takes PWM. |
| `hw plug FAN` | Back to normal (speed factor 1 too). |
| `hw writefail on\|off` | Every PWM write fails with EIO. |
| `hw remove FAN` / `hw return FAN` | The output is reported gone (device removed, driver unloaded) / back. |
| `hw add FAN [LABEL]` | A new output appears (with speed sensor `…/fanN` for `…/pwmN`). |
| `hw sensor ID gone\|back` | A temperature sensor goes away / comes back. |

## Scenarios

- **`desktop`** - a generic tower: a Super I/O chip (`nct6798`) with seven headers - CPU fan, AIO pump, front, rear
  and top case fans (rear and top may stop at 0 %), an empty header (reads 0 RPM; switched off and marked not
  connected, as the assistant leaves it) and a side fan - a GPU with its own fan, and CPU, GPU, board and NVMe
  temperatures. Set up: named sensors in groups, every fan calibrated against its own speed model (so the calibration
  check is quiet until a fault), curves `cpu`, `gpu`, `case`, profiles "Balanced" (running) and "Quiet".
- **`fresh`** - the same hardware on a first install: the daemon starts without a config and the setup assistant
  opens over the main window.

A scenario file has the shape `--print-scenario desktop` prints. `onboardingCompleted: false` starts without a config;
`config: "path/config.json"` (relative to the file) starts the daemon with that config instead of the generated one.
Curves a fan names must be `cpu`, `gpu` or `case`. Keep scenarios generic - LinFan runs on hardware nobody here has seen.

## How an agent uses it

1. Start it interactively (`dotnet run --project tools/gui-sim -- --speed 5`), wait for `ok ready`.
2. `tree` (or `tree #SomeSection` for less) to see what is on screen and the selector of each line.
3. `click <selector>` / `drag` / `type` / `key`; after anything the daemon must answer, `ticks 2`.
4. `shot <name>` and read the PNG; `assert` what must hold, so a script fails on its own.
5. Put the steps that worked in a script under `examples/` for the next release.

`examples/smoke.txt` walks: a narrow window and Settings › Fans, a fan's position menu, the bulk bar's position menu,
manual control with the power slider, and the daemon's 70-second calibration check - a fan at half speed (reported only
after 70 s), an unplugged fan (its 0 RPM notice comes at once; unplugged past 70 s the stall stays reported after it is
plugged back in).

## Limits

What still needs a real machine or a real window:

- **Tray icon, `--minimized`, single instance, autostart, the update check** - the app's own start-up is skipped.
- **Real DPI and fonts:** headless renders with Inter at the `scale` you set; real screens, fractional scaling, the
  system font fallback and the window frame (title bar, `WindowFrameTheme`) are not covered. `--window` shows the
  platform's window, but input still comes from the mouse.
- **Modal blocking** is checked by the simulator (`click` refuses a window behind a dialog), not by the OS.
- **Hardware behaviour** is a model: fans answer their PWM at once, temperatures stay where `hw temp` put them, no
  noise. Driver quirks, real stall behaviour, write latency and the backends themselves are not exercised.
- **Host details the simulator cannot redirect** (no seam, production code unchanged):
  - the fail-safe suggestion comes from this machine's CPU (`BackendFactory.DetectCpu`, read-only);
  - links and folder buttons (repository, release notes, "open folder") start the host's browser or file manager;
  - "Check now" under Settings › Program asks GitHub for the latest release;
  - the update notice keeps its own settings store on the default path (`MainController.Update`); the simulator never
    starts the automatic check that reads it, and the notice's dismiss button that writes it only appears after that
    check, so nothing touches it.
- With `--window`, `shot` renders the window without its popups (they are windows of their own there) - use an OS
  screenshot.
