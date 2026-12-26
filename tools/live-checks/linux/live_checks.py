#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Live checks for the installed LinFan service on real Linux hardware. See README.md in this folder.

The script never writes to a fan itself. It asks the daemon for full speed on one fan over the socket, and the daemon
ends that once no client is connected any more.
"""
import argparse
import glob
import json
import math
import os
import re
import signal
import socket
import stat
import subprocess
import sys
import time

UNIT = "linfan-daemon.service"
SOCKET = "/run/linfan/linfan.sock"
AUTO_MODES = "/run/linfan/auto-modes"
HWMON = "/sys/class/hwmon"
FULL = 255
MIN_RISE = 0.10  # full speed must lift the speed by this much, else the fan was at full speed already
FALL_SECONDS = 120  # some chips lower the output by one step a second
FALL_SHARE = 0.25  # of that rise the firmware must take back after a hand-back

results = []


class Abort(Exception):
    """A step the following ones build on did not work."""


def add(check, status, what, evidence=""):
    results.append({"check": check, "status": status, "what": what, "evidence": evidence})
    print(f"{status:<6} {check:<24} {what}" + (f"\n       {evidence}" if evidence else ""), flush=True)


def verdict(check, ok, what, evidence=""):
    add(check, "PASS" if ok else "FAIL", what, evidence)
    return ok


def run(*command, timeout=60):
    done = subprocess.run(command, capture_output=True, text=True, timeout=timeout)
    return done.returncode, done.stdout.strip()


def unit(prop):
    return run("systemctl", "show", UNIT, "-p", prop, "--value")[1]


def read(path):
    try:
        with open(path, encoding="utf-8") as file:
            return file.read().strip()
    except OSError:
        return None


def read_int(path):
    text = read(path)
    try:
        return int(text)
    except (TypeError, ValueError):
        return None


def number(value):
    """A JSON number; None for a missing one and for the "NaN" of an unreadable channel."""
    try:
        value = float(value)
    except (TypeError, ValueError):
        return None
    return value if math.isfinite(value) else None


class Daemon:
    """One connection to the daemon. Read it all the time: the server drops a client with unread snapshots."""

    def __init__(self):
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.settimeout(10)
        self.sock.connect(SOCKET)
        self.buffer = b""
        self.held = None

    def __enter__(self):
        return self

    def __exit__(self, error, *_):
        # Closing ends the manual value too, but not while another client (a GUI) is connected.
        if error and self.held:
            try:
                self.send("setFanAuto", target=self.held)
                # Closing with snapshots unread would reset the connection and drop the command.
                self.wait(lambda s: not fan_of(s, self.held)["manualOverride"], 5)
            except OSError:
                pass  # the daemon is gone; its unit has restored the fans
        self.sock.close()

    def send(self, command, **fields):
        self.sock.sendall(json.dumps({"command": command, **fields}).encode() + b"\n")

    def snapshot(self):
        while b"\n" not in self.buffer:
            data = self.sock.recv(65536)
            if not data:
                raise ConnectionError("the daemon closed the connection")
            self.buffer += data
        line, self.buffer = self.buffer.split(b"\n", 1)
        return json.loads(line)

    def wait(self, condition, seconds):
        """The first snapshot that meets the condition, else None; reads for at most about that long."""
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            snap = self.snapshot()
            if condition(snap):
                return snap
        return None


def connect(seconds=20):
    end = time.monotonic() + seconds
    while True:
        try:
            return Daemon()
        except OSError:
            if time.monotonic() > end:
                raise Abort(f"no connection to {SOCKET} within {seconds} s") from None
            time.sleep(0.2)


def in_control(snap):
    """Active, not a dry run, no fail-safe (sent as the name of its state, "None" without one)."""
    return snap["status"] == "Active" and not snap["dryRun"] and snap.get("failSafe") in (None, "None")


def fan_of(snap, fan_id):
    return next((fan for fan in snap["fans"] if fan["id"] == fan_id), None)


def channel_path(channel_id):
    """The sysfs path of a fan or speed id: <chip>/pwmN or, with two chips of one name, <chip>@<bus address>/pwmN."""
    key, _, channel = (channel_id or "").rpartition("/")
    chip, _, address = key.partition("@")
    if not re.fullmatch(r"(pwm|fan)\d+", channel):
        return None
    file = channel + ("_input" if channel.startswith("fan") else "")
    found = []
    for folder in glob.glob(f"{HWMON}/hwmon*"):
        if read(f"{folder}/name") == chip and os.path.exists(f"{folder}/{file}"):
            if not address or os.path.basename(os.path.realpath(f"{folder}/device")) == address:
                found.append(f"{folder}/{file}")
    return found[0] if len(found) == 1 else None


def recorded_mode(fan_id):
    """The firmware mode the daemon noted for the fan before it first wrote to it."""
    for line in (read(AUTO_MODES) or "").splitlines():
        parts = line.split("\t")
        if len(parts) == 3 and parts[0] == fan_id:
            return int(parts[2])
    return None


def below_full_in_manual():
    """Channels in manual mode below full speed: nobody regulates them once the daemon is gone."""
    left = []
    for enable in sorted(glob.glob(f"{HWMON}/hwmon*/pwm*_enable")):
        pwm = enable.removesuffix("_enable")
        value = read_int(pwm)
        if read_int(enable) == 1 and value is not None and value < FULL:
            left.append(f"{read(os.path.dirname(pwm) + '/name')}/{os.path.basename(pwm)}={value}")
    return left


def journal(*options):
    log = run("journalctl", "-u", UNIT, "-b", "--no-pager", "-o", "short-iso", *options)[1]
    return [line for line in log.splitlines() if not line.startswith("-- ")]


def health():
    active, enabled = unit("ActiveState"), unit("UnitFileState")
    verdict("service.state", active == "active" and enabled == "enabled", "service runs and starts at boot",
            f"{active}, {enabled}")
    restarts = unit("NRestarts")
    verdict("service.restarts", restarts == "0", "systemd did not have to restart it", f"NRestarts={restarts}")
    verdict("service.failsafe", "restore" in unit("ExecStopPost") and unit("WatchdogUSec") not in ("", "0", "infinity"),
            "restore after every stop and the watchdog are set", f"WatchdogUSec={unit('WatchdogUSec')}")

    # A user without access to the system journal gets "No entries" and exit code 0.
    if not journal():
        add("service.log", "MANUAL", "the journal is not readable")
    else:
        lines = journal("-p", "warning")
        add("service.log", "MANUAL" if lines else "PASS", "no warnings in the journal since boot",
            "\n       ".join(lines[-15:]))

    try:
        info = os.stat(SOCKET)
        verdict("ipc.socket", stat.S_IMODE(info.st_mode) & 0o007 == 0, "socket closed to other users",
                f"mode {stat.S_IMODE(info.st_mode):04o}, uid {info.st_uid}, gid {info.st_gid}")
        with connect(5) as daemon:
            snap = daemon.snapshot()
    except (OSError, Abort) as error:
        verdict("ipc.snapshot", False, "a snapshot over the socket", str(error))
        return
    verdict("ipc.snapshot", in_control(snap),
            "daemon active, in control, no fail-safe",
            f"version={snap.get('daemonVersion')} status={snap['status']} dryRun={snap['dryRun']} "
            f"failSafe={snap.get('failSafe')} hottest={snap['hottestTempC']} limit={snap.get('failSafeTempC')}")
    for fan in snap["fans"]:
        add("ipc.fan", "INFO", fan["id"], f"'{fan['name']}' rpm={fan.get('rpm')} pwm={fan['pwm']} mode={fan['mode']} "
            f"state={fan.get('controlState')} controllable={fan['canControl']} path={channel_path(fan['id'])}")


def hold_full_speed(daemon, fan_id, path):
    def held(snap):
        # The override counts from the command on; the mode shows that it was written (nct6775 reads its manual as 0).
        fan = fan_of(snap, fan_id)
        return fan["controlState"] == "Manual" and fan["pwm"] == FULL and read_int(path + "_enable") in (0, 1)

    daemon.held = fan_id
    daemon.send("setManualPwm", target=fan_id, value=FULL)
    if daemon.wait(held, 10) is None:
        raise Abort("the daemon did not set the fan to full speed within 10 s")


def settled_rpm(daemon, fan_id, seconds=45):
    """The speed once it stopped climbing (three readings within 1.5 %), else the last one."""
    last, end = [], time.monotonic() + seconds
    while time.monotonic() < end:
        rpm = number(fan_of(daemon.snapshot(), fan_id).get("rpm"))
        if rpm is None:
            raise Abort("the fan's speed became unreadable")
        # Sampled every 3 s: some chips refresh a speed only every other second, equal readings then prove nothing.
        if not last or time.monotonic() - last[-1][0] >= 3:
            last.append((time.monotonic(), rpm))
            recent = [value for _, value in last[-3:]]
            if len(recent) == 3 and max(recent) - min(recent) <= 0.015 * max(recent):
                break
    return last[-1][1]


def wait_for_mode(path, mode, seconds):
    start = time.monotonic()
    while time.monotonic() - start < seconds:
        if read_int(path + "_enable") == mode:
            return time.monotonic() - start
        time.sleep(0.1)
    return None


def hand_back(fan_id):
    path = channel_path(fan_id)
    if path is None:
        raise Abort(f"no single sysfs channel belongs to {fan_id}")
    with connect() as daemon:
        snap = daemon.snapshot()
        fan = fan_of(snap, fan_id)
        if fan is None:
            raise Abort("the daemon does not list this fan: " + ", ".join(f["id"] for f in snap["fans"]))
        if not in_control(snap):
            raise Abort("the daemon is not in control (dry run or fail-safe)")
        if not fan["canControl"]:
            raise Abort(f"the fan is read-only ({fan.get('readOnlyReason')})")
        if fan.get("controlState") not in ("HardwareAuto", "Curve"):
            raise Abort(f"the fan is in use (state {fan.get('controlState')}) - close the GUI, end calibrations")
        if any(f["fanId"] == fan_id and f.get("isPump") for f in (snap.get("config") or {}).get("fans", [])):
            raise Abort("the fan is a pump: LinFan never hands it back to the firmware")
        rpm_path = channel_path(fan.get("tachometer"))
        rest = number(fan.get("rpm"))
        if not rest:
            raise Abort("the fan reports no speed, so nothing here could be measured")
        without_curve = fan["controlState"] == "HardwareAuto"
        before = read_int(path + "_enable")
        if before is None:
            raise Abort("the channel has no readable mode (pwmN_enable)")

        hold_full_speed(daemon, fan_id, path)
        full = settled_rpm(daemon, fan_id)
        auto = recorded_mode(fan_id) or (before if before >= 2 else None)
        if auto is None:
            raise Abort("the firmware mode of the channel is unknown")
        if not verdict("control.full-speed", full >= rest * (1 + MIN_RISE), "the daemon drives the fan up",
                       f"{rest:.0f} -> {full:.0f} rpm, pwm {read_int(path)}, firmware mode {auto}"):
            raise Abort("the fan does not follow its PWM output or ran at full speed already")

    # Nobody is connected now. Watched through sysfs: the daemon looks for a client once per tick, so connecting again at
    # once would keep the manual value alive.
    if without_curve:
        released = wait_for_mode(path, auto, 15) is not None
    else:
        time.sleep(10)
        released = True
    mode = read_int(path + "_enable")
    with connect() as daemon:
        released = released and not fan_of(daemon.snapshot(), fan_id)["manualOverride"]
        verdict("handback.disconnect", released, "a lost connection ends manual control",
                f"mode {mode}, expected {auto if without_curve else 'curve'}")
        hold_full_speed(daemon, fan_id, path)
        full = settled_rpm(daemon, fan_id, 20)
        run("systemctl", "stop", UNIT)
    if not check_released("handback.stop", path, auto, "systemctl stop hands the fan back"):
        raise Abort("a fan may be unregulated, so the service starts again at once")
    # The mode bit alone proves little: the speed has to come down again too.
    target, start = full - FALL_SHARE * (full - rest), time.monotonic()
    rpm = read_int(rpm_path) if rpm_path else None
    while rpm is not None and rpm > target and time.monotonic() - start < FALL_SECONDS:
        time.sleep(1)
        rpm = read_int(rpm_path)
    evidence = f"{full:.0f} -> {rpm} rpm after {time.monotonic() - start:.0f} s ({fan.get('tachometer')})"
    if not rpm:
        add("handback.firmware", "MANUAL", "the firmware regulates again: look whether the fan spins", evidence)
    else:
        verdict("handback.firmware", rpm <= target, "the firmware regulates again", evidence)

    run("systemctl", "start", UNIT)
    with connect() as daemon:
        daemon.snapshot()
        hold_full_speed(daemon, fan_id, path)
        old_pid = unit("MainPID")
        run("systemctl", "kill", "--kill-whom=main", "--signal=KILL", UNIT)
        took = wait_for_mode(path, auto, 15)
        # Before systemd starts the next daemon, whose own start-up restore would hide a missing ExecStopPost.
        by_unit = took is not None and unit("MainPID") in ("0", "")
        restored = restore_succeeded(3)
    verdict("handback.crash", by_unit and restored, "after SIGKILL the unit hands the fans back before the restart",
            f"mode {read_int(path + '_enable')}, expected {auto}, restore {'ok' if restored else 'FAILED'}"
            + (f", after {took:.1f} s" if took is not None else ""))
    with connect(30) as daemon:
        snap = daemon.wait(in_control, 15)
    verdict("service.recovers", snap is not None and unit("MainPID") not in ("0", old_pid),
            "systemd starts the daemon again", f"NRestarts={unit('NRestarts')}")


def restore_succeeded(seconds=0):
    """Whether the unit's own restore ran and handed back every channel (it exits 1 otherwise)."""
    end = time.monotonic() + seconds
    while True:
        state = unit("ExecStopPost")
        if "code=exited" in state:
            return "status=0" in state
        if time.monotonic() >= end:
            return False
        time.sleep(0.1)


def check_released(check, path, auto, what):
    mode, left, restored = read_int(path + "_enable"), below_full_in_manual(), restore_succeeded()
    return verdict(check, mode == auto and not left and restored, what,
                   f"mode {mode}, expected {auto}, restore {'ok' if restored else 'FAILED'}"
                   + (f"; left in manual below full speed: {', '.join(left)}" if left else ""))


def fan_checks(fan_id):
    # The default for these ends the script without the finally below, with the service still stopped.
    stops = (signal.SIGTERM, signal.SIGHUP, signal.SIGINT)
    for signum in stops:
        if signal.getsignal(signum) != signal.SIG_IGN:
            signal.signal(signum, lambda received, _: sys.exit(128 + received))
    try:
        hand_back(fan_id)
    except (Abort, OSError, subprocess.TimeoutExpired) as error:
        add("aborted", "FAIL", "the fan checks did not finish", str(error))
    finally:
        for signum in stops:
            signal.signal(signum, signal.SIG_IGN)
        run("systemctl", "start", UNIT)
        run("systemctl", "reset-failed", UNIT)  # clears the restart the SIGKILL check caused
    try:
        with connect() as daemon:
            running = daemon.wait(in_control, 15) is not None
    except (Abort, OSError):
        running = False
    verdict("service.final", running, "the service runs and is in control again",
            "" if running else "hand the fans to the firmware: sudo /opt/linfan/LinFan.Daemon restore")


def result_folder(parent):
    folder = os.path.join(parent, time.strftime("linfan-live-checks-%Y%m%d-%H%M%S"))
    os.mkdir(folder)
    return folder


def save(folder):
    system = {"kernel": os.uname().release, "board": read("/sys/class/dmi/id/board_name"),
              "bios": read("/sys/class/dmi/id/bios_version")}
    files = {
        "results.json": json.dumps({"system": system, "results": results}, indent=2, ensure_ascii=False),
        "journal.txt": "\n".join(journal()),
    }
    for name, text in files.items():
        with open(os.path.join(folder, name), "x", encoding="utf-8") as file:
            file.write(text + "\n")
    if "SUDO_UID" in os.environ:
        for path in (*(os.path.join(folder, name) for name in files), folder):
            os.chown(path, int(os.environ["SUDO_UID"]), int(os.environ["SUDO_GID"]), follow_symlinks=False)


def main():
    parser = argparse.ArgumentParser(description="Live checks for the installed LinFan service.")
    parser.add_argument("--fan", metavar="ID", help="also check control and hand-back on this fan, e.g. nct6776/pwm1 "
                        "(needs root, restarts the service, drives the fan up to full speed)")
    parser.add_argument("--out", default=".", help="where the result folder goes (default: here)")
    args = parser.parse_args()
    if args.fan and os.geteuid() != 0:
        parser.error("--fan needs root (sudo)")
    if args.fan and unit("ActiveState") != "active":
        parser.error(f"{UNIT} is not running")

    try:
        folder = result_folder(args.out)
    except OSError as error:
        parser.error(f"--out: {error}")

    try:
        health()
        if args.fan:
            fan_checks(args.fan)
    finally:
        save(folder)
    failed = sum(result["status"] == "FAIL" for result in results)
    manual = sum(result["status"] == "MANUAL" for result in results)
    print(f"\n{failed} failed, {manual} to look at. Results: {folder}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
