# Linux live checks

Release checks that need real hardware: a Linux machine with LinFan installed as a service and a real fan. Everything
the tests can cover (`dotnet test`, the GUI simulator) is left out. Needs Python 3 and systemd, nothing else; copy
`live_checks.py` to the machine and run it there, over SSH too.

| Variant | Command | Takes |
|---|---|---|
| Health | `python3 live_checks.py` (as a member of the `linfan` group, able to read the journal) | seconds |
| + control and hand-back | `sudo python3 live_checks.py --fan nct6776/pwm1` | 1-4 min |

Without root the health part lists every fan with its id. Pick one for `--fan` that has a speed sensor, follows its PWM
output and does not run at full speed at rest. Close the GUI first: it would keep manual control alive.

## What `--fan` does

1. Asks the daemon for full speed on that fan: the speed must rise by 10 % or more.
2. Closes the connection: the daemon must end manual control.
3. `systemctl stop` at full speed: every channel must be handed back and the speed must come down. Some chips lower the
   output by one step a second, so this waits up to 2 minutes. If the hand-back fails, the service starts again at once.
4. SIGKILL at full speed: the unit's `ExecStopPost` must hand every channel back before systemd starts the daemon again.

A pump is refused: LinFan never hands one back to the firmware.

Not covered: a hand-back from a low or stopped fan. Every hand-back here starts at full speed.

## Safety

- The script never writes to a fan. It only asks the daemon, and only for full speed on the one fan.
- If it dies, the daemon ends manual control by itself, as long as no other client (a GUI) is connected.
- It starts the service again at the end, also after Ctrl+C or a dropped SSH connection, and checks that it is in control.
  Only a SIGKILL of the script itself can leave the service stopped (the fans are with the firmware then):
  `sudo systemctl start linfan-daemon`. The configuration is not changed.
- Emergency restore: `sudo /opt/linfan/LinFan.Daemon restore`.

## Results

Exit code 0 without a `FAIL`. `MANUAL` means someone has to look, e.g. at warnings in the journal; the SIGKILL
of an earlier `--fan` run shows up there until the next boot. The folder
`linfan-live-checks-<time>` (under `--out`, default: the current folder) holds `results.json` and `journal.txt`. The
journal names sensors, fans and users who connected - read it before you share it.
