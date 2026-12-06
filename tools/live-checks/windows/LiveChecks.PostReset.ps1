# SPDX-License-Identifier: GPL-3.0-or-later
# Post-reset: does the BIOS reset the fan registers during POST when LinFan ended without handing the fans back?
# Prepare holds one mainboard fan fast over IPC (every other fan at full speed), kills the service (as Windows would end a
# process at shutdown) and reboots; a one-shot SYSTEM task reads the fans after the boot BEFORE LinFan starts, then puts
# the service back. Dot-sourced; functions only.
#
# Fail-safe:
#  - Only a controllable Super-I/O fan with a speed sensor is held, never a pump, hidden or busy fan, only at ~90 % and
#    only for the seconds between the hold and the reboot. Every other controllable fan is set to full speed first, so
#    the freeze after the kill leaves nothing slow.
#  - Recovery (Invoke-ServiceRecovery) always runs in this order: installer settings, untrusted marker when needed,
#    service start; logging only afterwards. The task is removed only when the service runs with the installer's
#    settings, otherwise it stays and retries at the next start or logon (and on its dead-man trigger).
#  - Without a PASS verdict after a kill, a restore marker of the current boot is planted before the service starts: the
#    service then distrusts LHM's saved defaults (which may be the frozen values) and hands fans back at 100 %.

$script:BusyStates = @('Calibrating', 'Identifying', 'IdentifyThrottled', 'Coupling', 'CouplingThrottled', 'FailSafe',
    'Failed', 'NotControllable', 'FullSpeed', 'Stopped', 'Manual')
$script:PumpName = '(?i)pump|pumpe|aio|kraken'
$script:HighPwm = 230         # ~90 %
$script:DeadManMinutes = 10   # after registration; the kill must come at least 5 min before it
$script:TempMarginC = 20      # no kill when the hottest sensor is this close to the fail-safe limit

# ---------------------------------------------------------------- pure parts

# Linear interpolation over the calibration samples (raw PWM -> RPM); $null without at least two samples.
function Get-InterpolatedRpm($Samples, [int]$Pwm) {
    $s = @($Samples | Where-Object { $null -ne $_.pwm -and $null -ne $_.rpm } | Sort-Object { [int]$_.pwm })
    if ($s.Count -lt 2) { return $null }
    if ($Pwm -le [int]$s[0].pwm) { return [double]$s[0].rpm }
    if ($Pwm -ge [int]$s[-1].pwm) { return [double]$s[-1].rpm }
    for ($i = 1; $i -lt $s.Count; $i++) {
        $a = $s[$i - 1]; $b = $s[$i]
        if ($Pwm -le [int]$b.pwm) {
            $span = [int]$b.pwm - [int]$a.pwm
            if ($span -le 0) { return [double]$b.rpm }
            return [double]$a.rpm + ([double]$b.rpm - [double]$a.rpm) * ($Pwm - [int]$a.pwm) / $span
        }
    }
    [double]$s[-1].rpm
}

# The smallest distance between the held RPM and the BIOS baseline that a reboot can tell apart.
function Get-RequiredGap([double]$Baseline) { [math]::Max(300, 0.3 * $Baseline) }

# A held fan must turn like a fan at ~90 %: not stalled, not a header reading noise.
function Get-MinimumHeldRpm($Predicted) {
    if ($null -eq $Predicted) { return 200 }
    [math]::Max(200, 0.5 * [double]$Predicted)
}

function Test-PumpLike($Fan, $Cfg, $PumpIds) {
    ($Fan.id -in $PumpIds) -or ($Fan.name -match $script:PumpName) -or
    ($Cfg -and ($Cfg.isPump -or $Cfg.name -match $script:PumpName))
}

# Ordered hold attempts, ~90 % only. $Fans = snapshot fans, $ConfigFans = config fan entries, $Baseline = speed sensor
# id -> RPM. Only Super-I/O channels (/lpc/): what POST does to a GPU or USB controller proves nothing here.
function Get-HoldCandidates($Fans, $ConfigFans, $Baseline, $PumpIds) {
    $out = @()
    foreach ($f in $Fans) {
        if ($f.id -notlike '/lpc/*') { continue }
        if (-not $f.canControl -or -not $f.tachometer) { continue }
        if ($f.controlState -and $f.controlState -in $script:BusyStates) { continue }
        if ($f.manualOverride) { continue }
        $cfg = @($ConfigFans | Where-Object { $_.fanId -eq $f.id }) | Select-Object -First 1
        if (Test-PumpLike $f $cfg $PumpIds) { continue }
        if ($cfg -and $cfg.hidden) { continue }
        if (-not $Baseline.ContainsKey($f.tachometer)) { continue }
        $base = [double]$Baseline[$f.tachometer]
        # Turns neither now nor on the BIOS curve: most likely nothing is plugged in.
        if ($base -lt 100 -and ($null -eq $f.rpm -or [double]$f.rpm -lt 100)) { continue }
        # The loop writes a manual value as asked: maxPwm limits curves, not a manual override (ControlLoop step 2b).
        $pwm = $script:HighPwm
        $pred = $null
        if ($cfg -and $cfg.calibration -and @($cfg.calibration.samples).Count -ge 2 -and
            (-not $cfg.calibration.tachometer -or $cfg.calibration.tachometer -eq $f.tachometer)) {
            $pred = Get-InterpolatedRpm $cfg.calibration.samples $pwm
        }
        $required = Get-RequiredGap $base
        # Rank: a predicted clear gap first (largest first), then fans without a calibration (lowest BIOS speed first),
        # then a predicted gap below the requirement (the measurement decides).
        if ($null -eq $pred) { $rank = 200000 + $base }
        else {
            $gap = [math]::Abs($pred - $base)
            if ($gap -ge $required) { $rank = 100000 - $gap } else { $rank = 300000 - $gap }
        }
        $out += [pscustomobject]@{
            FanId = $f.id; Name = $f.name; Tach = $f.tachometer; Pwm = $pwm; Baseline = $base
            Predicted = $pred; Required = $required; MinRpm = (Get-MinimumHeldRpm $pred); Rank = $rank
        }
    }
    @($out | Sort-Object Rank)
}

# The highest calibrated RPM of a fan, if its calibration belongs to its current speed sensor.
function Get-CalibratedMaxRpm($Cfg, [string]$Tach) {
    if (-not $Cfg -or -not $Cfg.calibration -or @($Cfg.calibration.samples).Count -lt 2) { return $null }
    if ($Cfg.calibration.tachometer -and $Cfg.calibration.tachometer -ne $Tach) { return $null }
    $m = (@($Cfg.calibration.samples | Where-Object { $null -ne $_.rpm }) | Measure-Object -Property rpm -Maximum).Maximum
    if ($m -gt 0) { [double]$m } else { $null }
}

# What a fan at full speed must turn at least: 80 % of its calibrated maximum, else clearly above its BIOS-curve speed;
# $null without a speed sensor (then the PWM read-back is all there is).
function Get-FullSpeedMinRpm($Fan, $Cfg, $Baseline) {
    if (-not $Fan.tachometer) { return $null }
    $max = Get-CalibratedMaxRpm $Cfg $Fan.tachometer
    if ($null -ne $max) { return 0.8 * $max }
    if ($Baseline -and $Baseline.ContainsKey($Fan.tachometer) -and [double]$Baseline[$Fan.tachometer] -ge 100) {
        $b = [double]$Baseline[$Fan.tachometer]
        return $b + (Get-RequiredGap $b)
    }
    $null
}

# Every other fan the service drives goes to full speed before the kill: frozen at 255 is the safe freeze. Fans the
# service leaves on firmware auto (hidden, or HardwareAuto now) and fans already at full speed are not touched.
function Get-FullSpeedTargets($Fans, $ConfigFans, $PumpIds, [string]$HeldId, $Baseline) {
    foreach ($f in $Fans) {
        if (-not $f.canControl -or $f.id -eq $HeldId) { continue }
        if ($f.controlState -in 'HardwareAuto', 'FullSpeed', 'NotControllable') { continue }
        $cfg = @($ConfigFans | Where-Object { $_.fanId -eq $f.id }) | Select-Object -First 1
        if (Test-PumpLike $f $cfg $PumpIds) { continue } # the pump guard holds pumps; manual values would floor at 30 %
        if ($cfg -and $cfg.hidden) { continue }
        [pscustomobject]@{ FanId = $f.id; MinRpm = (Get-FullSpeedMinRpm $f $cfg $Baseline) }
    }
}

# PASS: after the boot the fan is clearly away from the held speed and nearer its BIOS baseline. FAIL: still about where
# it was held (the BIOS kept the register). Anything between, or no reading: a human judges (MANUAL).
function Get-PostResetVerdict($Baseline, $Held, $After) {
    if ($null -eq $After) { return [pscustomobject]@{ Status = 'MANUAL'; Why = 'no RPM reading of the held fan after the boot' } }
    $gap = [math]::Abs([double]$Held - [double]$Baseline)
    if ($gap -le 0) { return [pscustomobject]@{ Status = 'MANUAL'; Why = 'held and baseline speed are equal' } }
    $dHeld = [math]::Abs([double]$After - [double]$Held)
    $dBase = [math]::Abs([double]$After - [double]$Baseline)
    if ($dHeld -ge 0.6 * $gap -and $dHeld -gt $dBase) { return [pscustomobject]@{ Status = 'PASS'; Why = 'left the held speed, back near the BIOS curve' } }
    if ($dHeld -le 0.25 * $gap) { return [pscustomobject]@{ Status = 'FAIL'; Why = 'still at the held speed: POST did not reset the fan register' } }
    [pscustomobject]@{ Status = 'MANUAL'; Why = 'between the held speed and the BIOS baseline' }
}

# How far the held fan moved from its held speed toward its baseline, as a share of the gap; $null without a reading or
# when the reading is not strictly between the two (faster than held, or past the baseline).
function Get-HeldMove($Baseline, $Held, $After) {
    if ($null -eq $After) { return $null }
    $lo = [math]::Min([double]$Held, [double]$Baseline)
    $hi = [math]::Max([double]$Held, [double]$Baseline)
    if ([double]$After -le $lo -or [double]$After -ge $hi) { return $null }
    [math]::Abs([double]$Held - [double]$After) / ($hi - $lo)
}

# The full-speed fans on the held fan's chip back up the held fan ($Witnesses: Clear when their speed after the kill was
# clearly away from their baseline; only those count). Any of them still at full speed fails the run; one that cannot be
# judged keeps the run from passing. A held fan between its two speeds (a warm CPU after the boot lifts the BIOS curve)
# passes only when it moved at least 40 % of the way to its baseline and at least two clear full-speed fans are back.
function Get-CombinedVerdict($Held, $HeldMove, $Witnesses) {
    $clear = @($Witnesses | Where-Object { $_.Clear })
    $failed = @($clear | Where-Object { $_.Status -eq 'FAIL' })
    $open = @($clear | Where-Object { $_.Status -ne 'PASS' -and $_.Status -ne 'FAIL' })
    if ($Held.Status -eq 'FAIL') { return $Held }
    if ($failed.Count) {
        return [pscustomobject]@{ Status = 'FAIL'; Why = "$($failed.Count) full-speed fan(s) still at full speed: POST did not reset every fan register" }
    }
    if ($Held.Status -eq 'PASS') {
        if ($open.Count) { return [pscustomobject]@{ Status = 'MANUAL'; Why = "$($Held.Why), but $($open.Count) full-speed fan(s) cannot be judged" } }
        return $Held
    }
    if ($null -ne $HeldMove -and $HeldMove -ge 0.4 -and $clear.Count -ge 2 -and $open.Count -eq 0) {
        return [pscustomobject]@{ Status = 'PASS'; Why = "$($Held.Why) ($([math]::Round(100 * $HeldMove)) % of the way back), and all $($clear.Count) full-speed fans with a clear gap are back at their BIOS speed" }
    }
    $Held
}

# The marker is due after a kill unless a PASS proved that POST put the fans back on firmware auto. Unknown = due.
function Test-MarkerDue($State) {
    if (-not $State) { return $true }
    if (-not $State.PSObject.Properties['Held'] -or -not $State.Held) { return $false }
    -not ($State.PSObject.Properties['Verdict'] -and $State.Verdict -eq 'PASS')
}

function Set-StateValue($State, [string]$Name, $Value) {
    if ($State -is [System.Collections.IDictionary]) { $State[$Name] = $Value }
    else { $State | Add-Member -NotePropertyName $Name -NotePropertyValue $Value -Force }
}

# Which earlier checks must have passed before a fan is frozen: the service writes and hands back cleanly.
function Get-FailedPreconditions($Results) {
    foreach ($id in 'health.markers', 'health.ipc.snapshot', 'handback.stop.restore', 'handback.restart') {
        $last = @($Results | Where-Object { $_.id -eq $id }) | Select-Object -Last 1
        if (-not $last) { "$id missing" } elseif ($last.status -ne 'PASS') { "$id $($last.status)" }
    }
}

# ---------------------------------------------------------------- recovery

function Write-UntrustedMarker {
    $path = Join-Path $script:Ctx.DataDir $script:PlantedMarkerName
    [IO.File]::WriteAllText($path, [string](Get-BootId), (New-Object Text.UTF8Encoding($false)))
    $path
}

# Settings, then the marker, then the start; each step on its own, nothing logged in between.
function Invoke-ServiceRecovery([bool]$PlantMarker) {
    $r = [ordered]@{
        SettingsOk = $false; Settings = ''; PlantMarker = $PlantMarker; Marker = $null; MarkerError = $null
        WasRunning = $false; Running = $false; StartError = $null
    }
    try { $s = Restore-ServiceSettings; $r.SettingsOk = $s.Ok; $r.Settings = $s.Evidence } catch { $r.Settings = "error: $($_.Exception.Message)" }
    try { $r.WasRunning = (Get-Service -Name $script:ServiceName).Status -eq 'Running' } catch { }
    if ($PlantMarker) {
        try { $r.Marker = Write-UntrustedMarker } catch { $r.MarkerError = $_.Exception.Message }
    }
    try {
        if (-not $r.WasRunning) {
            try { (Get-Service -Name $script:ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30)) } catch { }
            Start-Service -Name $script:ServiceName
        }
    }
    catch { $r.StartError = $_.Exception.Message }
    try { $r.Running = Wait-Until { (Get-Service -Name $script:ServiceName).Status -eq 'Running' } 30 } catch { }
    [pscustomobject]$r
}

# Logs what Invoke-ServiceRecovery did and removes the task only when the service is back as the installer left it.
function Complete-ServiceRecovery($R, [string]$Why) {
    $status = 'FAIL'; if ($R.SettingsOk) { $status = 'PASS' }
    Add-Check 'postreset.restore' $status "service settings back to the installer's ($Why)" $R.Settings
    if ($R.PlantMarker) {
        if ($R.Marker) {
            Add-Check 'postreset.untrusted-marker' 'PASS' 'restore marker of this boot planted before the service start: hand-backs go to 100 %, not to the possibly frozen saved defaults' $R.Marker
        }
        else { Add-Check 'postreset.untrusted-marker' 'FAIL' 'restore marker of this boot planted before the service start' $R.MarkerError }
        if ($R.WasRunning) {
            Add-Check 'postreset.untrusted-late' 'MANUAL' 'the service was already running when the marker was planted' 'it may have saved the frozen register values as its defaults: do not trust a hand-back in this boot'
        }
        Add-Check 'postreset.firmware-auto' 'MANUAL' 'fan registers may still hold the values LinFan froze' (
            'POST did not prove a reset. If the fans do not follow the BIOS curve after the next restart, the firmware gets ' +
            'them back only without standby power: shut down, unplug the PC (or switch the PSU off) for ~30 s, then start it.')
    }
    if ($R.Running) { Add-Check 'postreset.service-running' 'PASS' 'service running' }
    else { Add-Check 'postreset.service-running' 'FAIL' 'service running' "$($R.StartError)" }
    if ($R.Running -and $R.SettingsOk) {
        Unregister-AfterBootTask
        Add-Check 'postreset.task' 'INFO' 'after-boot task removed'
        return $true
    }
    Add-Check 'postreset.task-kept' 'FAIL' 'service not fully back - the after-boot task stays and retries at the next start or logon' 'or run Invoke-LiveChecks.ps1 -Phase Restore'
    $false
}

# The new start's log: serving, and the untrusted warning exactly when a marker was planted.
function Add-StartChecks($Mark, [bool]$Planted) {
    $serving = $false
    try { $serving = Wait-Until { (Select-Matching (Get-LogSince $Mark) $script:ReRunning).Count -gt 0 } 90 1000 } catch { }
    if ($serving) { Add-Check 'postreset.start' 'PASS' 'service serves after the start' }
    else { Add-Check 'postreset.start' 'FAIL' 'service serves after the start' 'no ControlLoop running line within 90 s' }
    $u = Select-Matching (Get-LogSince $Mark) $script:ReUntrusted
    if ($Planted) {
        if ($u.Count) { Add-Check 'postreset.untrusted' 'PASS' 'untrusted warning present (the planted marker works)' (Format-Lines $u 1) }
        else { Add-Check 'postreset.untrusted' 'FAIL' 'untrusted warning present (the planted marker works)' 'none - the service may hand fans back to frozen defaults' }
    }
    elseif ($u.Count) { Add-Check 'postreset.untrusted' 'FAIL' 'no untrusted warning: the killed process''s marker belongs to the old boot' (Format-Lines $u 1) }
    else { Add-Check 'postreset.untrusted' 'PASS' 'no untrusted warning: the killed process''s marker belongs to the old boot' }
}

# ---------------------------------------------------------------- run lock and pending boot work

# One machine-wide lock between the Run phase (from the task registration to the end of its recovery) and the after-boot
# phase, so a dead-man trigger never restores next to the script's own recovery. Never throws; a lock that cannot be
# had within $TimeoutSec is reported, not waited for longer.
function Enter-RunLock([int]$TimeoutSec) {
    $m = $null
    try {
        $m = New-Object System.Threading.Mutex($false, 'Global\LinFanLiveChecks')
        $got = $false
        try { $got = $m.WaitOne([TimeSpan]::FromSeconds($TimeoutSec)) }
        catch [System.Threading.AbandonedMutexException] { $got = $true } # its holder died: ours now
        if ($got) { return [pscustomobject]@{ Mutex = $m; Acquired = $true; Why = '' } }
        $m.Dispose()
        return [pscustomobject]@{ Mutex = $null; Acquired = $false; Why = "held by another run for more than $TimeoutSec s" }
    }
    catch {
        if ($m) { $m.Dispose() }
        [pscustomobject]@{ Mutex = $null; Acquired = $false; Why = $_.Exception.Message }
    }
}

function Exit-RunLock($Lock) {
    if (-not $Lock -or -not $Lock.Mutex) { return }
    try { $Lock.Mutex.ReleaseMutex() } catch { }
    try { $Lock.Mutex.Dispose() } catch { }
    $Lock.Mutex = $null
}

# Renames and deletes queued for the next boot are recorded, not refused; one touching LinFan or PawnIO is pointed out,
# because the reboot would change what runs after it.
function Add-PendingRenameCheck {
    $ops = @(Get-PendingFileRenames)
    if ($ops.Count -eq 0) { Add-Check 'run.pending-renames' 'INFO' 'no file renames queued for the next boot'; return }
    $text = @($ops | ForEach-Object { if ($_.To) { "$($_.From) -> $($_.To)" } else { "$($_.From) (delete)" } })
    $ours = @($text | Where-Object { $_ -match '(?i)linfan|pawnio' })
    $ev = ''
    if ($ours.Count) { $ev = "TOUCHES LINFAN OR PAWNIO: $($ours -join ' | '); " }
    $ev += "all: $(($text | Select-Object -First 20) -join ' | ')"
    if ($text.Count -gt 20) { $ev += " | (+$($text.Count - 20) more)" }
    Add-Check 'run.pending-renames' 'INFO' "$($ops.Count) file rename(s) or delete(s) queued for the next boot (PendingFileRenameOperations)" $ev
}
# ---------------------------------------------------------------- scheduled task and runner copy

function Copy-Runner {
    $runner = Join-Path $script:Ctx.StateRoot 'runner'
    New-ProtectedFolder $script:Ctx.StateRoot
    New-ProtectedFolder $runner
    Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.ps1' | Copy-Item -Destination $runner -Force
    Join-Path $runner 'Invoke-LiveChecks.ps1'
}

# Triggers: at startup, at logon (the startup trigger may not fire after a Fast Startup boot) and once at $DeadManAt (a
# dead-man switch: if the reboot never comes and the script is gone, the phase finds no new boot and restores). The
# phase can run any number of times and removes the task once the service is back.
function Register-AfterBootTask([string]$Script, [string]$RunDir, [datetime]$DeadManAt) {
    $ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $action = New-ScheduledTaskAction -Execute $ps -Argument (
        "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$Script`" -Phase AfterBoot -RunDir `"$RunDir`"")
    $atStartup = New-ScheduledTaskTrigger -AtStartup
    $atStartup.Delay = 'PT30S'
    $atLogon = New-ScheduledTaskTrigger -AtLogOn
    $atLogon.Delay = 'PT1M'
    $deadMan = New-ScheduledTaskTrigger -Once -At $DeadManAt
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
        -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 1)
    Register-ScheduledTask -TaskName $script:TaskName -TaskPath $script:TaskPath -Action $action `
        -Trigger @($atStartup, $atLogon, $deadMan) -Principal $principal -Settings $settings -Force | Out-Null
    $t = Get-ScheduledTask -TaskName $script:TaskName -TaskPath $script:TaskPath
    if ($t.Principal.UserId -notmatch 'SYSTEM') { throw "The after-boot task does not run as SYSTEM ($($t.Principal.UserId))." }
}

function Unregister-AfterBootTask {
    Get-ScheduledTask -TaskName $script:TaskName -TaskPath $script:TaskPath -ErrorAction SilentlyContinue |
        Unregister-ScheduledTask -Confirm:$false -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $script:Ctx.StateRoot 'pending.json') -Force -ErrorAction SilentlyContinue
}

function Get-PendingRun {
    $p = Join-Path $script:Ctx.StateRoot 'pending.json'
    if (-not (Test-Path -LiteralPath $p)) { return $null }
    Get-Content -Raw -LiteralPath $p | ConvertFrom-Json
}

# ---------------------------------------------------------------- holding fans over IPC

# Reads a snapshot on $Conn: the candidates plus what the later steps need. Throws while the service is in fail-safe or
# runs a device action.
function Get-PostResetView($Conn, $Baseline) {
    $snap = Read-PipeSnapshot $Conn 10000
    if (-not $snap) { throw 'No snapshot over IPC within 10 s.' }
    Assert-SnapshotQuiet $snap
    $config = $Conn.Config
    if (-not $config -and (Test-Path -LiteralPath $script:Ctx.ConfigPath)) { $config = Get-Content -Raw -Encoding UTF8 -LiteralPath $script:Ctx.ConfigPath | ConvertFrom-Json }
    $pumpIds = @()
    if ($snap.unwatchedPumps) { $pumpIds += @($snap.unwatchedPumps) }
    if ($snap.latchedPumps) { $pumpIds += @($snap.latchedPumps) }
    $configFans = @()
    if ($config) { $configFans = @($config.fans) }
    [pscustomobject]@{
        Snap = $snap; ConfigFans = $configFans; PumpIds = $pumpIds
        Candidates = @(Get-HoldCandidates $snap.fans $configFans $Baseline $pumpIds)
    }
}

function Assert-SnapshotQuiet($Snap) {
    if (Test-SnapshotFailSafe $Snap) { throw "The service is in fail-safe ($($Snap.failSafe))." }
    $busy = @()
    foreach ($p in 'calibration', 'identify', 'tachMapping') {
        if ($Snap.PSObject.Properties[$p] -and $Snap.$p -and $Snap.$p.running) { $busy += $p }
    }
    if ($busy.Count) { throw "A device action is running ($($busy -join ', '))." }
}

# Held = manual in the snapshot; with -MinPwm also written at least that high (the loop writes a manual value as asked,
# only a pump is raised to its floor).
function Test-HeldInSnapshot($Snap, [string]$FanId, [int]$MinPwm = 0) {
    $fan = Get-SnapshotFan $Snap $FanId
    [bool]($fan -and $fan.manualOverride -and (-not $fan.controlState -or $fan.controlState -eq 'Manual') -and
        ($MinPwm -le 0 -or ($null -ne $fan.pwm -and [int]$fan.pwm -ge $MinPwm)))
}

# Full-speed targets that are not there in this snapshot: not manual, PWM below 250, or (with a speed sensor) too slow.
function Get-NotAtFullSpeed($Snap, $Targets) {
    foreach ($t in $Targets) {
        if (-not (Test-HeldInSnapshot $Snap $t.FanId 250)) { $t.FanId; continue }
        if ($null -eq $t.MinRpm) { continue }
        $fan = Get-SnapshotFan $Snap $t.FanId
        if ($null -eq $fan.rpm -or [double]$fan.rpm -lt [double]$t.MinRpm) { $t.FanId }
    }
}

function Format-FullSpeed($Snap, $Targets, $FanIds) {
    (@($FanIds | ForEach-Object {
                $id = $_
                $f = Get-SnapshotFan $Snap $id
                $min = @($Targets | Where-Object { $_.FanId -eq $id } | ForEach-Object MinRpm) | Select-Object -First 1
                if (-not $f) { "$id=?" }
                else { "$id pwm=$($f.pwm) rpm=$(if ($null -ne $f.rpm) { [math]::Round([double]$f.rpm) } else { '-' }) need=$(if ($null -ne $min) { [math]::Round($min) } else { '-' })" }
            }) -join ', ')
}

# Sends the manual value and reads snapshots until the fan is held and its speed settled. Never sleeps: the reads are
# the clock (a client that stops reading loses the hold).
function Invoke-FanHold($Conn, $Candidate, [int]$TimeoutSec = 30) {
    Send-PipeCommand $Conn ([ordered]@{ command = 'setManualPwm'; target = [string]$Candidate.FanId; value = [int]$Candidate.Pwm })
    $t0 = Get-Date
    $rpms = New-Object System.Collections.ArrayList
    $last = $null
    $snap = $null
    while (((Get-Date) - $t0).TotalSeconds -lt $TimeoutSec) {
        $snap = Read-PipeSnapshot $Conn 10000
        if (-not $snap) { throw 'No snapshot from the service within 10 s while holding the fan.' }
        Assert-SnapshotQuiet $snap
        $fan = Get-SnapshotFan $snap $Candidate.FanId
        if (-not $fan) { throw "Fan $($Candidate.FanId) vanished from the snapshot." }
        $last = $fan
        if (-not (Test-HeldInSnapshot $snap $Candidate.FanId) -or $null -eq $fan.rpm) { $rpms.Clear(); continue }
        [void]$rpms.Add([double]$fan.rpm)
        if ($rpms.Count -ge 4 -and ((Get-Date) - $t0).TotalSeconds -ge 8) {
            $tail = @($rpms | Select-Object -Last 4)
            $spread = ($tail | Measure-Object -Maximum).Maximum - ($tail | Measure-Object -Minimum).Minimum
            $mid = Get-Median $tail
            if ($spread -le [math]::Max(60, 0.05 * $mid)) {
                # Steady is not enough: a stalled fan reads a steady 0.
                if ($mid -lt $Candidate.MinRpm) {
                    return [pscustomobject]@{ Held = $false; Rpm = $mid; Pwm = $fan.pwm; Snap = $snap; Why = "turns too slowly for ~90 % ($mid < $($Candidate.MinRpm) RPM): stalled or not a fan" }
                }
                return [pscustomobject]@{ Held = $true; Rpm = $mid; Pwm = $fan.pwm; Snap = $snap; Why = "controlState=$($fan.controlState)" }
            }
        }
    }
    $state = 'no snapshot'
    if ($last) { $state = "not held or not settled: manualOverride=$($last.manualOverride) controlState=$($last.controlState) rpm=$($last.rpm) pwm=$($last.pwm)" }
    [pscustomobject]@{ Held = $false; Rpm = (Get-Median $rpms); Pwm = $null; Snap = $snap; Why = $state }
}

function Release-FanHold($Conn, [string]$FanId) {
    try { Send-PipeCommand $Conn ([ordered]@{ command = 'setFanAuto'; target = $FanId }) } catch { }
}

# Released and confirmed in a snapshot, so the next attempt does not start next to a fan still held.
function Confirm-Released($Conn, [string]$FanId) {
    Release-FanHold $Conn $FanId
    for ($i = 0; $i -lt 6; $i++) {
        $snap = Read-PipeSnapshot $Conn 10000
        if ($snap) {
            $fan = Get-SnapshotFan $snap $FanId
            if ($fan -and -not $fan.manualOverride) { return }
        }
    }
    throw "Fan $FanId is still manual after setFanAuto."
}

# ---------------------------------------------------------------- phase 1: prepare and reboot

function Invoke-PostResetPrepare([ValidateSet('Restart', 'Shutdown')][string]$Reboot, $Baseline) {
    Step "Post-reset ($Reboot): hold one fan, kill the service, reboot"
    # Requested but not possible is MANUAL, not SKIP: this check gates a design decision, a quiet skip must not pass.
    $failed = @(Get-FailedPreconditions $script:Results)
    if ($failed.Count) { Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' "requested, but preconditions failed: $($failed -join ', ') - no fan was frozen"; return }
    $gui = @(Get-Process -Name 'LinFan.App' -ErrorAction SilentlyContinue)
    if ($gui.Count) { Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'requested, but the LinFan GUI runs (window or tray) - quit it completely, then run again'; return }
    if (-not $Baseline -or $Baseline.Count -eq 0) { Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'requested, but no BIOS baseline from the hand-back measurement'; return }
    $info = Get-ServiceInfo
    if (-not $info -or $info.State -ne 'Running') { Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'requested, but the service is not running'; return }
    $before = Get-ServiceSettings
    if (-not (Test-CanonicalSettings $before)) {
        Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' "requested, but the service settings are not the installer's to begin with: $(Format-ServiceSettings $before)"
        return
    }

    $conn = $null
    $state = $null
    $hold = $null
    $attemptFan = $null
    $fullSpeed = @()
    $taskRegistered = $false
    $settingsChanged = $false
    $killed = $false
    $rebootIssued = $false
    $lock = $null
    try {
        # A look first, on a connection closed again before the slow steps below: a client that stops reading for ~5 s
        # is dropped by the server.
        $conn = Open-LinFanPipe
        $view = Get-PostResetView $conn $Baseline
        Close-LinFanPipe $conn
        $conn = $null
        Add-Check 'postreset.candidates' 'INFO' 'hold candidates in order (fan, pwm, predicted RPM, BIOS baseline)' (
            (@($view.Candidates | Select-Object -First 6 | ForEach-Object { "$($_.FanId) pwm=$($_.Pwm) pred=$(if ($null -ne $_.Predicted) { [math]::Round($_.Predicted) } else { '?' }) base=$([math]::Round($_.Baseline))" }) -join ' | '))
        if ($view.Candidates.Count -eq 0) { Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'requested, but no mainboard fan qualifies (controllable, speed sensor and baseline, not a pump, hidden or busy)'; return }

        # The task first: whatever happens from here, the next boot or the dead-man trigger restores the service. The
        # lock keeps a dead-man run of this boot waiting until this script's own recovery is through.
        $lock = Enter-RunLock 0
        if (-not $lock.Acquired) { throw "Another live-check run holds the lock Global\LinFanLiveChecks ($($lock.Why))." }
        $runner = Copy-Runner
        $deadManAt = (Get-Date).AddMinutes($script:DeadManMinutes)
        $state = [ordered]@{
            Phase = 'preparing'; Variant = $Reboot; RunDir = $script:RunDir; StartedAt = $script:StartedAt
            BootId = (Get-BootId); Baseline = $Baseline; SettingsBefore = (Format-ServiceSettings $before); DeadManAt = $deadManAt.ToString('s')
        }
        Write-State $state
        Register-AfterBootTask $runner $script:RunDir $deadManAt
        $taskRegistered = $true
        ConvertTo-Json -InputObject ([ordered]@{ RunDir = $script:RunDir; At = (Get-Date).ToString('s') }) |
            Set-Content -Encoding UTF8 -LiteralPath (Join-Path $script:Ctx.StateRoot 'pending.json')
        Add-Check 'postreset.task' 'PASS' 'after-boot task registered (SYSTEM; at startup, at logon, dead-man once)' "$script:TaskPath$script:TaskName -> $runner; dead-man $($state.DeadManAt)"

        # From here on the pipe is read without pause until the kill.
        $conn = Open-LinFanPipe
        $serverPid = Get-PipeServerProcessId $conn
        if ($serverPid -ne $info.ProcessId) { throw "The pipe is served by pid $serverPid, not by the service (pid $($info.ProcessId)) - a daemon started by hand?" }
        $view = Get-PostResetView $conn $Baseline
        if ($view.Candidates.Count -eq 0) { Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'requested, but no fan qualifies any more'; return }
        foreach ($c in ($view.Candidates | Select-Object -First 3)) {
            $attemptFan = $c.FanId
            $h = Invoke-FanHold $conn $c
            $gap = $null
            if ($null -ne $h.Rpm) { $gap = [math]::Abs($h.Rpm - $c.Baseline) }
            $ev = "$($c.FanId) '$($c.Name)' pwm=$($c.Pwm): held=$($h.Held) rpm=$($h.Rpm) baseline=$([math]::Round($c.Baseline)) gap=$gap need=$([math]::Round($c.Required)) ($($h.Why))"
            if ($h.Held -and $null -ne $gap -and $gap -ge $c.Required) {
                $hold = [pscustomobject]@{ Candidate = $c; Rpm = $h.Rpm; Pwm = $h.Pwm; Snap = $h.Snap }
                Add-Check 'postreset.hold' 'PASS' 'one fan held at ~90 % over IPC, clearly away from its BIOS speed' $ev
                break
            }
            Add-Check 'postreset.hold-attempt' 'INFO' 'hold attempt rejected - released' $ev
            Confirm-Released $conn $c.FanId
            $attemptFan = $null
        }
        if (-not $hold) {
            Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'requested, but no fan could be held at ~90 % clearly away from its BIOS speed - a reboot would prove nothing'
            return
        }

        # Every other fan to full speed: the freeze after the kill then leaves nothing slow. The PWM in the snapshot is
        # the value LHM last wrote, not a register read, so a fan with a speed sensor must also speed up.
        $targets = @(Get-FullSpeedTargets $hold.Snap.fans $view.ConfigFans $view.PumpIds $hold.Candidate.FanId $Baseline)
        $fullSpeed = @($targets | ForEach-Object FanId)
        foreach ($id in $fullSpeed) { Send-PipeCommand $conn ([ordered]@{ command = 'setManualPwm'; target = [string]$id; value = 255 }) }
        $confirmed = $false
        $missing = @()
        $t0 = Get-Date
        while (((Get-Date) - $t0).TotalSeconds -lt 25) {
            $snap = Read-PipeSnapshot $conn 10000
            if (-not $snap) { throw 'No snapshot within 10 s while setting the other fans to full speed.' }
            $missing = @(Get-NotAtFullSpeed $snap $targets)
            if ($missing.Count -eq 0 -and (Test-HeldInSnapshot $snap $hold.Candidate.FanId)) { $confirmed = $true; break }
        }
        if (-not $confirmed) { throw "Not every other fan went to full speed: $(Format-FullSpeed $snap $targets $missing)" }
        Add-Check 'postreset.full-speed' 'PASS' 'every other fan the service drives (not pump, hidden or on firmware auto) manual at pwm 250 or more and spun up' (Format-FullSpeed $snap $targets $fullSpeed)

        if (($deadManAt - (Get-Date)).TotalMinutes -lt 5) { throw "Less than 5 min left before the dead-man trigger ($($state.DeadManAt)) - too slow to kill safely." }
        $why = @(Get-PendingReboot)
        if ($why.Count) { throw "Windows now waits for a reboot ($($why -join ', ')) - an update run could follow the reboot." }
        # Settings only now, a few hundred ms before the kill; the reads go on right after.
        $settingsChanged = $true
        if (-not (Set-HeldServiceSettings)) {
            throw "The service settings did not change to manual start without restart: $(Format-ServiceSettings (Get-ServiceSettings))"
        }

        # Last look right before the kill: two fresh snapshots in a row must pass everything.
        for ($look = 1; $look -le 2; $look++) {
            $snap = Read-PipeSnapshot $conn 10000
            if (-not $snap) { throw 'No snapshot within 10 s before the kill.' }
            Assert-SnapshotQuiet $snap
            if (-not (Test-HeldInSnapshot $snap $hold.Candidate.FanId)) { throw 'The hold ended before the kill - did a GUI start and release it?' }
            $notFull = @(Get-NotAtFullSpeed $snap $targets)
            if ($notFull.Count) { throw "Fans left full speed before the kill: $(Format-FullSpeed $snap $targets $notFull)" }
            if ($null -eq $snap.hottestTempC -or $null -eq $snap.failSafeTempC) { throw 'The snapshot has no hottest temperature or fail-safe limit - no kill without them.' }
            $hot = [double]$snap.hottestTempC
            $limit = [double]$snap.failSafeTempC
            if ([double]::IsNaN($hot) -or $limit -le 0 -or $hot -ge $limit - $script:TempMarginC) {
                throw "Too hot to freeze the fans: hottest $hot C, limit $limit C (needs at least $($script:TempMarginC) C below)."
            }
        }
        $svcPid = (Get-ServiceInfo).ProcessId
        $serverPid = Get-PipeServerProcessId $conn
        if ($svcPid -le 0 -or $svcPid -ne $info.ProcessId -or $serverPid -ne $svcPid) {
            throw "The service process changed (service pid $svcPid, pipe server $serverPid, was $($info.ProcessId))."
        }
        if (@(Get-Process -Name 'LinFan.App' -ErrorAction SilentlyContinue).Count) { throw 'The LinFan GUI started - it would take the fans over after the kill.' }
        if (-not (Get-ScheduledTask -TaskName $script:TaskName -TaskPath $script:TaskPath -ErrorAction SilentlyContinue)) { throw 'The after-boot task is gone - nothing would restore the service after the reboot.' }
        $onDisk = Read-State
        if (-not $onDisk -or $onDisk.Phase -eq 'done') { throw "state.json is missing or already done ($($onDisk.Phase)) - the after-boot phase would not measure." }
        $state.Phase = 'killed'
        $state.Held = [ordered]@{
            FanId = $hold.Candidate.FanId; Name = $hold.Candidate.Name; Tach = $hold.Candidate.Tach; Pwm = $hold.Candidate.Pwm
            Rpm = $hold.Rpm; Baseline = $hold.Candidate.Baseline; ServicePid = $svcPid; HottestC = $hot; FullSpeed = $fullSpeed
        }
        Write-State $state
        Stop-Process -Id $svcPid -Force
        $killed = $true
        Close-LinFanPipe $conn
        $conn = $null
        Add-Check 'postreset.settings' 'PASS' 'service on manual start, no failure restart (until the after-boot phase)' (Format-ServiceSettings (Get-ServiceSettings))

        $stopped = Wait-Until { (Get-Service -Name $script:ServiceName).Status -eq 'Stopped' } 10
        Start-Sleep -Seconds 6 # a failure restart would come after 3 s
        $now = Get-ServiceInfo
        if (-not $stopped -or $now.State -ne 'Stopped') { throw "The service did not stay stopped after the kill (state $($now.State), pid $($now.ProcessId)) - a failure restart?" }
        Add-Check 'postreset.kill' 'PASS' 'service killed without hand-back and not restarted' "pid $svcPid, hottest before $hot C"

        $after = Get-FanList 'postreset-list-after-kill'
        $rpm = $null
        if ($after.Speeds.Contains($hold.Candidate.Tach)) { $rpm = $after.Speeds[$hold.Candidate.Tach].Rpm }
        $state.Held.RpmAfterKill = $rpm
        $state.Held.HottestAfterKill = $after.Hottest
        if ($null -eq $rpm -or [math]::Abs($rpm - $hold.Rpm) -gt [math]::Abs($rpm - $hold.Candidate.Baseline)) {
            Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' "the fan left the held speed right after the kill (rpm $rpm, held $($hold.Rpm), BIOS $($hold.Candidate.Baseline)) - the firmware took it back without a reboot; not rebooted"
            return
        }
        Add-Check 'postreset.held-after-kill' 'PASS' 'the fan keeps the held speed after the kill' "rpm $rpm (held $($hold.Rpm)); hottest sensor $($after.Hottest) C"
        # The full-speed fans on the held fan's chip are a second witness for the after-boot verdict: frozen they stay
        # fast, reset they drop to their BIOS speed. What POST does to another chip, a GPU or a USB hub proves nothing
        # here. A fan counts only with its own speed sensor, the baseline of a running fan and full speed after the kill.
        $chip = $hold.Candidate.FanId -replace '/control/\d+$', ''
        $seen = @($hold.Candidate.Tach)
        $state.FullSpeedFans = @(foreach ($t in $targets) {
                $tach = (Get-SnapshotFan $snap $t.FanId).tachometer
                if (-not $t.FanId.StartsWith("$chip/") -or -not $tach -or -not $tach.StartsWith("$chip/") -or $tach -in $seen) { continue }
                $seen += $tach
                if (-not $Baseline.ContainsKey($tach) -or [double]$Baseline[$tach] -lt 100) { continue }
                if (-not $after.Speeds.Contains($tach) -or $null -eq $after.Speeds[$tach].Rpm) { continue }
                $rpm = [double]$after.Speeds[$tach].Rpm
                if ($null -ne $t.MinRpm -and $rpm -lt [double]$t.MinRpm) { continue }
                [ordered]@{ FanId = $t.FanId; Tach = $tach; Rpm = $rpm; Baseline = [double]$Baseline[$tach] }
            })

        $state.Phase = 'rebooting'
        $state.RebootAt = (Get-Date).ToString('s')
        Write-State $state
        Write-Host ''
        Write-Host "Rebooting ($Reboot). After the boot the task finishes the run and writes the zip next to $script:RunDir." -ForegroundColor Green
        if ($Reboot -eq 'Shutdown') { Write-Host 'Full shutdown: power the PC on again (do not unplug it).' -ForegroundColor Green }
        try { Stop-Transcript | Out-Null } catch { }
        $rebootIssued = $true
        if ($Reboot -eq 'Restart') { Restart-Computer -Force }
        else {
            # /s without /hybrid is a full shutdown (S5) even with Fast Startup on; Windows 10 has no /full.
            & "$env:SystemRoot\System32\shutdown.exe" /s /f /t 0
            if ($LASTEXITCODE -ne 0) { throw "shutdown.exe exited with $LASTEXITCODE." }
        }
        Start-Sleep -Seconds 180
        # Still here: the reboot did not happen. Fans are frozen without a watchdog - restore now.
        $rebootIssued = $false
        Start-Transcript -Path (Join-Path $script:RunDir 'transcript-run.txt') -Append | Out-Null
        Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'the reboot did not happen within 180 s - restored and started the service'
    }
    catch {
        $rebootIssued = $false
        Add-Check 'postreset.error' 'FAIL' 'post-reset prepare ran through' $_.Exception.Message
        if (-not (@($script:Results | Where-Object { $_.id -eq 'postreset.verdict' }).Count)) {
            Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'prepare stopped before the reboot (see postreset.error)'
        }
    }
    finally {
        if (-not $rebootIssued) {
            # Closing the pipe alone ends manual control only when no other client watches - release explicitly.
            if ($conn) {
                if ($attemptFan) { Release-FanHold $conn $attemptFan }
                foreach ($id in $fullSpeed) { Release-FanHold $conn $id }
                Close-LinFanPipe $conn
            }
            if ($settingsChanged -or $killed -or $taskRegistered) {
                # After a kill in this boot the killed process's marker already makes the start untrusted; the planted
                # one changes nothing then, and keeps the rule simple: kill without PASS = marker.
                $rec = Invoke-ServiceRecovery -PlantMarker $killed
                [void](Complete-ServiceRecovery $rec 'no reboot followed')
                if ($killed -and $rec.Running) {
                    Add-Check 'postreset.restart' 'INFO' 'service started again in the boot of the kill' 'untrusted until the next restart (not a Fast Startup shutdown): every hand-back in this boot ends at 100 %, and later health runs in this boot fail health.markers and log.known-bad'
                }
            }
            if ($state) {
                $state.Phase = 'done'
                $v = @($script:Results | Where-Object { $_.id -eq 'postreset.verdict' }) | Select-Object -Last 1
                if ($v) { $state.Verdict = $v.status }
                try { Write-State $state } catch { }
            }
        }
        Exit-RunLock $lock
    }
}

# ---------------------------------------------------------------- phase 2: after the boot (SYSTEM task)

# Measures and judges only; the caller restores the service in its finally. Returns what the restore needs.
function Invoke-PostResetAfterBoot {
    $state = Read-State
    if (-not $state) { throw "No state.json in $script:RunDir." }
    $killed = [bool]($state.PSObject.Properties['Held'] -and $state.Held)
    if ($state.Phase -eq 'done') {
        return [pscustomobject]@{ Done = $true; MarkerDue = (Test-MarkerDue $state); State = $state }
    }
    Step 'Post-reset after the boot: read the fans before LinFan starts'
    $verdict = 'MANUAL'
    try {
        $bootNow = Get-BootId
        $bootType = Get-BootType
        $typeText = 'unknown'
        if ($null -ne $bootType) {
            $typeText = '0x{0:X}' -f $bootType
            $kind = @{ 0 = 'cold boot'; 1 = 'Fast Startup (hybrid)'; 2 = 'resume from hibernation' }[$bootType]
            if ($kind) { $typeText += " = $kind" }
        }
        Add-Check 'postreset.boot-type' 'INFO' "boot type $typeText (Kernel-Boot 27)" "variant $($state.Variant)"
        if ($bootNow -le [long]$state.BootId) {
            Add-Check 'postreset.boot-id' 'FAIL' 'BootId advanced' "before $($state.BootId), now $bootNow (dead-man trigger or a run without reboot)"
            Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'no new boot since the prepare phase'
        }
        elseif ($state.Phase -ne 'rebooting' -or -not $killed) {
            Add-Check 'postreset.boot-id' 'PASS' 'BootId advanced' "before $($state.BootId), now $bootNow"
            Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' "the prepare phase ended in '$($state.Phase)' - nothing to compare"
        }
        elseif ((Get-Service -Name $script:ServiceName).Status -ne 'Stopped') {
            Add-Check 'postreset.boot-id' 'PASS' 'BootId advanced' "before $($state.BootId), now $bootNow"
            Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' "the service was already $((Get-Service -Name $script:ServiceName).Status) - it may have written the fans; void"
        }
        else {
            Add-Check 'postreset.boot-id' 'PASS' 'BootId advanced' "before $($state.BootId), now $bootNow"
            # Give drivers and the BIOS curve time after the boot, then read until the held fan's sensor shows up.
            $up = (Get-Uptime).TotalSeconds
            if ($up -lt 60) { Start-Sleep -Seconds ([int](60 - $up)) }
            $held = $state.Held
            # A run prepared by an older copy of the scripts has no full-speed fans recorded: the held fan alone decides.
            $others = @()
            if ($state.PSObject.Properties['FullSpeedFans'] -and $state.FullSpeedFans) { $others = @($state.FullSpeedFans) }
            $otherReads = @{}
            foreach ($o in $others) { $otherReads[$o.Tach] = @() }
            $reads = @()
            $deadline = (Get-Date).AddSeconds(120)
            $n = 0
            $listErrors = @()
            # Six reads ~5 s apart; the verdict takes the last three, so a fan still settling after the boot has time.
            while ((Get-Date) -lt $deadline -and $reads.Count -lt 6) {
                $n++
                # One failed read this early in the boot must not cost the verdict of a whole reboot run: try again.
                try {
                    $l = Get-FanList "postreset-list-after-boot-$n"
                    if ($l.Speeds.Contains($held.Tach) -and $null -ne $l.Speeds[$held.Tach].Rpm) { $reads += $l.Speeds[$held.Tach].Rpm }
                    foreach ($o in $others) {
                        if ($l.Speeds.Contains($o.Tach) -and $null -ne $l.Speeds[$o.Tach].Rpm) { $otherReads[$o.Tach] += $l.Speeds[$o.Tach].Rpm }
                    }
                }
                catch { $listErrors += "read $($n): $($_.Exception.Message)" }
                if ($reads.Count -lt 6) { Start-Sleep -Seconds 5 }
            }
            $afterRpm = Get-Median @($reads | Select-Object -Last 3)
            $hv = Get-PostResetVerdict $held.Baseline $held.Rpm $afterRpm
            $witnesses = @(foreach ($o in $others) {
                    $or = @($otherReads[$o.Tach])
                    $w = [pscustomobject]@{ Status = 'MANUAL'; Why = 'fewer than 2 reads' }
                    if ($or.Count -ge 2) {
                        $m = Get-Median @($or | Select-Object -Last 3)
                        # A running fan that reads (almost) nothing lost its signal or stalled - that is no reset.
                        if ($m -lt 100) { $w = [pscustomobject]@{ Status = 'MANUAL'; Why = 'no signal' } }
                        else { $w = Get-PostResetVerdict $o.Baseline $o.Rpm $m }
                    }
                    $clear = [math]::Abs([double]$o.Rpm - [double]$o.Baseline) -ge (Get-RequiredGap ([double]$o.Baseline))
                    $what = "$($w.Status): $($w.Why)"; if (-not $clear) { $what = 'gap too small, not counted' }
                    [pscustomobject]@{
                        Clear = $clear; Status = $w.Status
                        Text  = "$($o.FanId) full $([math]::Round([double]$o.Rpm)) / BIOS $([math]::Round([double]$o.Baseline)) -> after boot $($or -join '/') ($what)"
                    }
                })
            if ($witnesses.Count) {
                Add-Check 'postreset.full-speed-after-boot' 'INFO' 'full-speed fans on the held fan''s chip after the boot (RPM after the kill / BIOS baseline -> after the boot)' (($witnesses | ForEach-Object Text) -join '; ')
            }
            $v = Get-CombinedVerdict $hv (Get-HeldMove $held.Baseline $held.Rpm $afterRpm) $witnesses
            $verdict = $v.Status
            $ev = "$($held.FanId) '$($held.Name)' held pwm=$($held.Pwm) at $([math]::Round([double]$held.Rpm)) RPM " +
                "(after kill $($held.RpmAfterKill)); BIOS baseline $([math]::Round([double]$held.Baseline)); after boot $($reads -join '/') -> $afterRpm (median of the last 3). $($v.Why)"
            if ($listErrors.Count) { $ev += " Failed reads: $($listErrors -join '; ')" }
            Add-Check 'postreset.verdict' $v.Status "POST resets the fan register ($($state.Variant))" $ev
        }
    }
    catch {
        Add-Check 'postreset.error' 'FAIL' 'after-boot measurement ran through' $_.Exception.Message
        if (-not (@($script:Results | Where-Object { $_.id -eq 'postreset.verdict' }).Count)) {
            Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'the after-boot phase failed before the verdict (see postreset.error)'
        }
        $verdict = 'MANUAL'
    }
    Set-StateValue $state 'Verdict' $verdict
    try { Write-State $state } catch { }
    [pscustomobject]@{ Done = $false; MarkerDue = (Test-MarkerDue $state); State = $state }
}
