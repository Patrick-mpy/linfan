# SPDX-License-Identifier: GPL-3.0-or-later
# Shared helpers of the Windows live checks: results, service settings, CLI calls, log reading, the diagnosis bundle and
# the summary. Dot-sourced by Invoke-LiveChecks.ps1; defines functions only. Windows PowerShell 5.1, ASCII only.

$script:ServiceName = 'LinFan'
$script:TaskPath = '\LinFan\'
$script:TaskName = 'LinFan live checks - after boot'
$script:BootIdKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters'
$script:ServiceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$script:ServiceName"
# A restore marker of a process that never ran (pid 0, start ticks 0) with the current BootId: the service treats LHM's
# saved defaults as untrusted for this boot (src/LinFan.Hardware.Windows/LhmRestoreMarker.cs). The next boot's first
# writer deletes it.
$script:PlantedMarkerName = 'lhm-restore.0.0.marker'

# Service log texts (src/LinFan.Daemon/ControlLoopService.cs, SynchronizedFanController.cs, LoopHangWatchdog.cs,
# src/LinFan.Hardware.Windows/WindowsLhmBackend.cs). The daemon's file log writes WRN/ERR/CRT (FileLoggerProvider.cs).
$script:ReStartup = 'LinFan\.Startup: LinFan \d'
$script:ReRunning = 'ControlLoop running'
$script:ReStopped = 'ControlLoop stopped - fail-safe RestoreDefaults done'
# A restore that went wrong: the backend's problems (ERR, logged once per change - so a clean restore logs no line of its
# own, only the stop line above) or the restore step itself failing (WRN).
$script:ReRestoreBad = '\[(ERR|CRT)\]|RestoreDefaults failed'
$script:ReUntrusted = 'Another LinFan process controlled fans in this Windows session'
$script:ReLevel = '^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+ \[(WRN|ERR|CRT)\]'
# Lines that are a finding whatever their level.
$script:KnownBad = [ordered]@{
    'untrusted restore (foreign marker of this boot)' = $script:ReUntrusted
    'PawnIO driver missing or outdated'               = 'The PawnIO driver is (not installed|outdated)'
    'only graphics-card sensors found'                = 'Only graphics-card sensors were found'
    'fail-safe triggered'                             = 'FAIL-SAFE \('
    'hang watchdog fired'                             = 'The control loop has not run for|The restore did not finish within'
    'restore failed'                                  = 'RestoreDefaults: (?!all fan channels back)|The restore failed'
    'IPC client dropped as stalled'                   = 'stopped reading \(\d+ snapshots pending\)'
    'hardware gate blocked'                           = 'Hardware gate blocked'
}

# ---------------------------------------------------------------- context

# Never throws: the after-boot and restore paths need the context to put the service back even when WMI misbehaves.
function Initialize-Context {
    $svc = $null
    try { $svc = Get-CimInstance Win32_Service -Filter "Name='$script:ServiceName'" } catch { }
    $daemon = $null
    if ($svc -and $svc.PathName -match '^\s*"([^"]+)"') { $daemon = $Matches[1] }
    elseif ($svc -and $svc.PathName -match '^\s*(\S+)') { $daemon = $Matches[1] }
    if (-not $daemon -or -not (Test-Path -LiteralPath $daemon)) {
        $daemon = Join-Path $env:ProgramFiles 'LinFan\App\LinFan.Daemon.exe'
    }
    $dataDir = Join-Path $env:ProgramData 'linfan'
    $script:Ctx = [pscustomobject]@{
        ServiceRegistered = [bool]$svc
        DaemonExe         = $daemon
        GuiExe            = Join-Path (Split-Path -Parent $daemon) 'LinFan.App.exe'
        DataDir           = $dataDir
        ConfigPath        = Join-Path $dataDir 'config.json'
        LogPath           = Join-Path $dataDir 'logs\linfan.log'
        PlausibilityLog   = Join-Path $dataDir 'logs\plausibility.log'
        StateRoot         = Join-Path $env:ProgramData 'linfan-live-checks'
    }
}

# ---------------------------------------------------------------- folders

# The after-boot phase runs as SYSTEM and writes into the run folder and runs the runner copy: neither may be writable
# by ordinary users (a planted script or junction would run or write as SYSTEM). Readable by everyone, as before.
function New-ProtectedFolder([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        $item = Get-Item -LiteralPath $Path -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$Path is a link or junction - refusing to use it." }
    }
    else {
        New-Item -ItemType Directory -Force -Path $Path | Out-Null
    }
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $inherit = [System.Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    $none = [System.Security.AccessControl.PropagationFlags]::None
    foreach ($entry in @(@('S-1-5-18', 'FullControl'), @('S-1-5-32-544', 'FullControl'), @('S-1-5-32-545', 'ReadAndExecute'))) {
        $sid = New-Object System.Security.Principal.SecurityIdentifier($entry[0])
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule($sid, $entry[1], $inherit, $none, 'Allow')
        $acl.AddAccessRule($rule)
    }
    [IO.Directory]::SetAccessControl($Path, $acl)
}

# ---------------------------------------------------------------- results

$script:Results = New-Object System.Collections.ArrayList

function Add-Check {
    param(
        [Parameter(Mandatory)][string]$Id,
        [Parameter(Mandatory)][ValidateSet('PASS', 'FAIL', 'SKIP', 'MANUAL', 'INFO')][string]$Status,
        [Parameter(Mandatory)][string]$Title,
        [string]$Evidence = ''
    )
    $r = [pscustomobject]@{
        id = $Id; status = $Status; title = $Title; evidence = $Evidence; at = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss')
    }
    [void]$script:Results.Add($r)
    $color = switch ($Status) { 'PASS' { 'Green' } 'FAIL' { 'Red' } 'MANUAL' { 'Magenta' } 'SKIP' { 'DarkYellow' } default { 'Cyan' } }
    Write-Host ("  [{0}] {1} - {2}" -f $Status, $Id, $Title) -ForegroundColor $color
    if ($Evidence) { Write-Host "         $Evidence" -ForegroundColor DarkGray }
    if ($script:RunDir) { Save-Results }
}

function Save-Results {
    ConvertTo-Json -InputObject @($script:Results) -Depth 4 |
        Set-Content -Encoding UTF8 -LiteralPath (Join-Path $script:RunDir 'results.json')
}

function Import-Results {
    $path = Join-Path $script:RunDir 'results.json'
    if (-not (Test-Path -LiteralPath $path)) { return }
    # Windows PowerShell 5.1 emits a JSON array as one pipeline item; foreach enumerates it.
    foreach ($r in (Get-Content -Raw -Encoding UTF8 -LiteralPath $path | ConvertFrom-Json)) { [void]$script:Results.Add($r) }
}

function Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Yellow }

# ---------------------------------------------------------------- state across the reboot

function Read-State {
    $path = Join-Path $script:RunDir 'state.json'
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    Get-Content -Raw -Encoding UTF8 -LiteralPath $path | ConvertFrom-Json
}

function Write-State($State) {
    ConvertTo-Json -InputObject $State -Depth 8 | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $script:RunDir 'state.json')
}

# A DWORD that PowerShell reads as a signed int; the daemon reads it as (uint) - the same bits, never negative.
function Get-BootId { [uint32]([int64][int](Get-ItemPropertyValue -Path $script:BootIdKey -Name BootId) -band 0xFFFFFFFFL) }

function Get-Uptime { (Get-Date) - (Get-CimInstance Win32_OperatingSystem).LastBootUpTime }

# Kernel-Boot event 27 of this boot: 0x0 cold boot, 0x1 Fast Startup (hybrid), 0x2 resume from hibernation.
function Get-BootType {
    $since = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.AddMinutes(-2)
    $e = Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Microsoft-Windows-Kernel-Boot'; Id = 27; StartTime = $since } `
        -MaxEvents 1 -ErrorAction SilentlyContinue
    if (-not $e) { return $null }
    [int]$e.Properties[0].Value
}

# ---------------------------------------------------------------- service

function Get-ServiceInfo {
    $s = Get-CimInstance Win32_Service -Filter "Name='$script:ServiceName'"
    if (-not $s) { return $null }
    [pscustomobject]@{ State = $s.State; ProcessId = [int]$s.ProcessId; PathName = $s.PathName; StartMode = $s.StartMode }
}

# Read from the registry, not from sc.exe: sc's text is localized. The SCM writes these values itself on every change.
function Get-ServiceSettings {
    $k = Get-ItemProperty -LiteralPath $script:ServiceKey -ErrorAction SilentlyContinue
    if (-not $k) { return $null }
    $actions = @()
    $reset = $null
    $bytes = $null
    if ($k.PSObject.Properties['FailureActions']) { $bytes = [byte[]]$k.FailureActions }
    if ($bytes -and $bytes.Length -ge 20) {
        # SERVICE_FAILURE_ACTIONS as the SCM stores it: reset period, two string offsets, action count, action offset,
        # then (type, delay) pairs. Type 0 none, 1 restart, 2 reboot, 3 run command.
        $reset = [BitConverter]::ToUInt32($bytes, 0)
        $count = [BitConverter]::ToUInt32($bytes, 12)
        $offset = [BitConverter]::ToUInt32($bytes, 16)
        if ($offset -lt 20 -or $offset -ge $bytes.Length) { $offset = 20 }
        for ($i = 0; $i -lt $count -and ($offset + 8 * $i + 8) -le $bytes.Length; $i++) {
            $actions += [pscustomobject]@{
                Type  = [BitConverter]::ToUInt32($bytes, $offset + 8 * $i)
                Delay = [BitConverter]::ToUInt32($bytes, $offset + 8 * $i + 4)
            }
        }
    }
    $flag = $null
    if ($k.PSObject.Properties['FailureActionsOnNonCrashFailures']) { $flag = [int]$k.FailureActionsOnNonCrashFailures }
    $delayed = 0
    if ($k.PSObject.Properties['DelayedAutostart']) { $delayed = [int]$k.DelayedAutostart }
    [pscustomobject]@{
        Start = [int]$k.Start; DelayedAutostart = $delayed; ResetSec = $reset; Actions = $actions; NonCrashFlag = $flag
    }
}

function Format-ServiceSettings($s) {
    if (-not $s) { return '(service not registered)' }
    $acts = @($s.Actions | ForEach-Object { "$($_.Type)/$($_.Delay)" }) -join ','
    "start=$($s.Start) delayed=$($s.DelayedAutostart) reset=$($s.ResetSec) actions=[$acts] failureflag=$($s.NonCrashFlag)"
}

# What Install-LinFan.ps1 sets: automatic start, restart after 3 s three times, counter reset after 60 s, failure flag on.
function Test-CanonicalSettings($s) {
    if (-not $s) { return $false }
    $restarts = @($s.Actions | Where-Object { $_.Type -eq 1 -and $_.Delay -eq 3000 })
    ($s.Start -eq 2) -and ($s.ResetSec -eq 60) -and (@($s.Actions).Count -eq 3) -and ($restarts.Count -eq 3) -and ($s.NonCrashFlag -eq 1)
}

# The post-reset run's settings: manual start and no restart, so nothing starts LinFan before the after-boot phase read
# the fans and a kill is not answered by a restart.
function Test-HeldSettings($s) {
    if (-not $s) { return $false }
    $restarts = @($s.Actions | Where-Object { $_.Type -ne 0 })
    ($s.Start -eq 3) -and ($restarts.Count -eq 0)
}

function Invoke-Sc([string[]]$Arguments) {
    $out = & "$env:SystemRoot\System32\sc.exe" @Arguments
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = (@($out) -join ' ') }
}

function Set-HeldServiceSettings {
    [void](Invoke-Sc @('config', $script:ServiceName, 'start=', 'demand'))
    # '""' reaches sc.exe as an empty argument: no failure actions at all.
    [void](Invoke-Sc @('failure', $script:ServiceName, 'reset=', '0', 'actions=', '""'))
    [void](Invoke-Sc @('failureflag', $script:ServiceName, '0'))
    Test-HeldSettings (Get-ServiceSettings)
}

# Always the installer's values, never a saved copy: whatever the run did, the service ends up as the setup leaves it.
# Tried up to three times; read back from the registry each time.
function Restore-ServiceSettings {
    $evidence = @()
    for ($try = 1; $try -le 3; $try++) {
        $codes = @()
        foreach ($sc in @(
                @('config', $script:ServiceName, 'start=', 'auto'),
                @('failure', $script:ServiceName, 'reset=', '60', 'actions=', 'restart/3000/restart/3000/restart/3000'),
                @('failureflag', $script:ServiceName, '1'))) {
            try { $codes += (Invoke-Sc $sc).ExitCode } catch { $codes += "error: $($_.Exception.Message)" }
        }
        $s = $null
        try { $s = Get-ServiceSettings } catch { }
        $evidence += "try $try`: sc $($codes -join '/'), now $(Format-ServiceSettings $s)"
        if (Test-CanonicalSettings $s) { return [pscustomobject]@{ Ok = $true; Evidence = ($evidence -join '; ') } }
        Start-Sleep -Seconds 2
    }
    [pscustomobject]@{ Ok = $false; Evidence = ($evidence -join '; ') }
}

# Reasons Windows needs a reboot that may turn the post-reset reboot into a long update run: these block.
function Get-PendingReboot {
    $reasons = @()
    if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { $reasons += 'CBS RebootPending' }
    if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') { $reasons += 'Windows Update RebootRequired' }
    $reasons
}

# File renames or deletes queued for the next boot (PendingFileRenameOperations): common and quick, so only recorded.
# Pairs of source and target; an empty target means delete.
function Get-PendingFileRenames {
    $sm = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -ErrorAction SilentlyContinue
    if (-not $sm -or -not $sm.PSObject.Properties['PendingFileRenameOperations']) { return @() }
    $v = @($sm.PendingFileRenameOperations)
    for ($i = 0; $i -lt $v.Count; $i += 2) {
        if (-not $v[$i]) { continue }
        $to = ''
        if ($i + 1 -lt $v.Count) { $to = $v[$i + 1] }
        [pscustomobject]@{ From = [string]$v[$i]; To = [string]$to }
    }
}
function Wait-Until([scriptblock]$Condition, [int]$TimeoutSec, [int]$IntervalMs = 500) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        if (& $Condition) { return $true }
        Start-Sleep -Milliseconds $IntervalMs
    }
    [bool](& $Condition)
}

function Get-Markers { @(Get-ChildItem -LiteralPath $script:Ctx.DataDir -Filter 'lhm-restore.*.marker' -ErrorAction SilentlyContinue) }

# The boot id a marker was written in (its content), $null when unreadable.
function Get-MarkerBootId([string]$Path) {
    try {
        $text = [IO.File]::ReadAllText($Path).Trim()
        [uint32]$v = 0
        if ([uint32]::TryParse($text, [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$v)) { return $v }
    }
    catch { }
    $null
}

function Get-ScmEvents([datetime]$Since) {
    @(Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = $Since } `
            -ErrorAction SilentlyContinue | Where-Object { $_.Message -match 'LinFan' } | Sort-Object TimeCreated)
}

# ---------------------------------------------------------------- service log

function Read-Shared([string]$Path, [long]$Offset = 0) {
    if (-not (Test-Path -LiteralPath $Path)) { return '' }
    $fs = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite, Delete')
    try {
        if ($Offset -gt $fs.Length) { $Offset = 0 }
        [void]$fs.Seek($Offset, 'Begin')
        (New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)).ReadToEnd()
    }
    finally { $fs.Dispose() }
}

function Split-Lines([string]$Text) { @($Text -split "`r?`n" | Where-Object { $_ }) }

function Get-LogMark {
    $len = 0
    if (Test-Path -LiteralPath $script:Ctx.LogPath) { $len = (Get-Item -LiteralPath $script:Ctx.LogPath).Length }
    [pscustomobject]@{ Length = $len }
}

function Get-LogSince($Mark) {
    $path = $script:Ctx.LogPath
    $cur = 0
    if (Test-Path -LiteralPath $path) { $cur = (Get-Item -LiteralPath $path).Length }
    if ($cur -ge $Mark.Length) { return Split-Lines (Read-Shared $path $Mark.Length) }
    # Rolled over since the mark: the rest of the old file, then the new one.
    Split-Lines ((Read-Shared "$path.1" $Mark.Length) + (Read-Shared $path 0))
}

# The log from the last service start on (the start line itself included); the rolled file too when the start is in it.
function Get-LogSinceLastStart {
    $lines = Split-Lines (Read-Shared $script:Ctx.LogPath)
    $idx = Find-LastIndex $lines $script:ReStartup
    if ($idx -lt 0) {
        $lines = @(Split-Lines (Read-Shared "$($script:Ctx.LogPath).1")) + $lines
        $idx = Find-LastIndex $lines $script:ReStartup
    }
    if ($idx -lt 0) { return @() }
    @($lines[$idx..($lines.Count - 1)])
}

function Find-LastIndex($Lines, [string]$Pattern) {
    for ($i = $Lines.Count - 1; $i -ge 0; $i--) { if ($Lines[$i] -match $Pattern) { return $i } }
    -1
}

function Select-Matching($Lines, [string]$Pattern) { @($Lines | Where-Object { $_ -match $Pattern }) }

# Pure: what a stretch of the service log says. Used for every log check.
function Get-LogScan($Lines) {
    $levels = @{ WRN = @(); ERR = @(); CRT = @() }
    foreach ($l in $Lines) { if ($l -match $script:ReLevel) { $levels[$Matches[1]] += $l } }
    $bad = [ordered]@{}
    foreach ($name in $script:KnownBad.Keys) {
        $hits = Select-Matching $Lines $script:KnownBad[$name]
        if ($hits.Count) { $bad[$name] = $hits }
    }
    [pscustomobject]@{
        Lines = @($Lines).Count; Started = (Select-Matching $Lines $script:ReStartup).Count
        Running = (Select-Matching $Lines $script:ReRunning).Count
        Warnings = $levels.WRN; Errors = @($levels.ERR) + @($levels.CRT); KnownBad = $bad
    }
}

function Format-Lines($Lines, [int]$Max = 3) {
    $sel = @($Lines | Select-Object -First $Max | ForEach-Object { if ($_.Length -gt 220) { $_.Substring(0, 220) + '...' } else { $_ } })
    $text = $sel -join ' || '
    if (@($Lines).Count -gt $Max) { $text += " || (+$(@($Lines).Count - $Max) more)" }
    $text
}

# Adds the log checks for one stretch of the log; $Prefix names the occasion (health, handback.restart, postreset.start).
# -UntrustedExpected: the run planted a marker on purpose (post-reset without a PASS), so the untrusted warning is due.
function Add-LogChecks([string]$Prefix, $Lines, [switch]$UntrustedExpected) {
    if ($UntrustedExpected) {
        $u = Select-Matching $Lines $script:ReUntrusted
        $Lines = @($Lines | Where-Object { $_ -notmatch $script:ReUntrusted })
        Add-Check "$Prefix.log.untrusted" 'INFO' "untrusted warning expected (marker planted by the post-reset run): $($u.Count) line(s)"
    }
    $scan = Get-LogScan $Lines
    if ($scan.Started -lt 1) { Add-Check "$Prefix.log.start" 'FAIL' 'service start line in the log' "no '$script:ReStartup' line in $($scan.Lines) lines"; return }
    Add-Check "$Prefix.log.start" 'PASS' 'service start line in the log' (Format-Lines (Select-Matching $Lines $script:ReStartup) 1)
    if ($scan.Running -ge 1) { Add-Check "$Prefix.log.running" 'PASS' 'control loop running after the start' }
    else { Add-Check "$Prefix.log.running" 'FAIL' 'control loop running after the start' "no 'ControlLoop running' line" }
    if ($scan.Errors.Count) { Add-Check "$Prefix.log.errors" 'FAIL' 'no ERR/CRT lines since the start' (Format-Lines $scan.Errors 5) }
    else { Add-Check "$Prefix.log.errors" 'PASS' 'no ERR/CRT lines since the start' "$($scan.Lines) lines read" }
    if ($scan.KnownBad.Count) {
        $ev = @($scan.KnownBad.Keys | ForEach-Object { "$_ : $(Format-Lines $scan.KnownBad[$_] 1)" }) -join ' | '
        Add-Check "$Prefix.log.known-bad" 'FAIL' 'no known-bad pattern since the start' $ev
    }
    else { Add-Check "$Prefix.log.known-bad" 'PASS' 'no known-bad pattern since the start' (($script:KnownBad.Keys) -join ', ') }
    # A WRN can be expected (a calibration note) or a finding; a human or agent reads it.
    if ($scan.Warnings.Count) { Add-Check "$Prefix.log.warnings" 'MANUAL' "$($scan.Warnings.Count) WRN line(s) since the start - read them" (Format-Lines $scan.Warnings 5) }
    else { Add-Check "$Prefix.log.warnings" 'PASS' 'no WRN lines since the start' }
}

# ---------------------------------------------------------------- CLI

# Start-Process, not '& exe 2>&1': under ErrorActionPreference Stop a line on stderr (list prints warnings there) throws.
function Invoke-Cli([string]$Arguments, [string]$Name, [int]$TimeoutSec = 60) {
    $out = Join-Path $script:RunDir "$Name.txt"
    $err = "$out.err"
    $p = Start-Process -FilePath $script:Ctx.DaemonExe -ArgumentList $Arguments -NoNewWindow -PassThru `
        -RedirectStandardOutput $out -RedirectStandardError $err
    [void]$p.Handle # cache the handle, or ExitCode stays empty in Windows PowerShell
    if (-not $p.WaitForExit($TimeoutSec * 1000)) {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        throw "LinFan.Daemon.exe $Arguments did not finish within $TimeoutSec s."
    }
    $lines = @(Get-Content -LiteralPath $out -Encoding UTF8 -ErrorAction SilentlyContinue) +
        @(Get-Content -LiteralPath $err -Encoding UTF8 -ErrorAction SilentlyContinue)
    [pscustomobject]@{ ExitCode = $p.ExitCode; Lines = $lines; File = $out }
}

# Pure: the speed sensors and fan channels of a 'list' output. Values are printed invariant ("662.4 RPM", "n/a").
function ConvertFrom-ListOutput($Lines) {
    $section = ''
    $temps = [ordered]@{}
    $speeds = [ordered]@{}
    $fans = [ordered]@{}
    $warnings = @()
    foreach ($l in $Lines) {
        if ($l -match '^Temperature sensors') { $section = 'temp'; continue }
        if ($l -match '^Speed sensors') { $section = 'rpm'; continue }
        if ($l -match '^Fan channels') { $section = 'fan'; continue }
        if ($l -match '^Warning: ') { $warnings += $l; continue }
        if ($l -notmatch '\[(/[^\]]+)\]\s*$') { continue }
        $id = $Matches[1]
        if ($section -eq 'temp' -and $l -match '\s(-?\d+(?:\.\d+)?)\s+\S*C\s+\[') {
            $temps[$id] = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture)
        }
        elseif ($section -eq 'rpm' -and $l -match '^\s+(.*?)\s+(-?\d+(?:\.\d+)?|n/a)\s*RPM\s+\[') {
            $value = $null
            if ($Matches[2] -ne 'n/a') { $value = [double]::Parse($Matches[2], [Globalization.CultureInfo]::InvariantCulture) }
            $speeds[$id] = [pscustomobject]@{ Id = $id; Name = $Matches[1].Trim(); Rpm = $value }
        }
        elseif ($section -eq 'fan' -and $l -match '^\s+(.*?)\s+pwm=') {
            $fans[$id] = [pscustomobject]@{ Id = $id; Name = $Matches[1].Trim(); Controllable = ($l -match '\scontrollable\s') }
        }
    }
    $hottest = $null
    if ($temps.Count) { $hottest = ($temps.Values | Measure-Object -Maximum).Maximum }
    [pscustomobject]@{ Temps = $temps; Hottest = $hottest; Speeds = $speeds; Fans = $fans; Warnings = $warnings }
}

function Get-FanList([string]$Name) {
    $r = Invoke-Cli 'list' $Name
    $parsed = ConvertFrom-ListOutput $r.Lines
    $parsed | Add-Member -NotePropertyName ExitCode -NotePropertyValue $r.ExitCode
    $parsed | Add-Member -NotePropertyName File -NotePropertyValue $r.File
    $parsed
}

function Get-Median($Values) {
    $v = @($Values | Where-Object { $null -ne $_ } | Sort-Object)
    if ($v.Count -eq 0) { return $null }
    if ($v.Count % 2) { return [double]$v[[int][math]::Floor($v.Count / 2)] }
    ([double]$v[$v.Count / 2 - 1] + [double]$v[$v.Count / 2]) / 2
}

# ---------------------------------------------------------------- diagnosis bundle and summary

function Save-DiagnosisBundle {
    $dir = Join-Path $script:RunDir 'diagnosis'
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $copies = [ordered]@{
        'config.json'      = $script:Ctx.ConfigPath
        'linfan.log'       = $script:Ctx.LogPath
        'linfan.log.1'     = "$($script:Ctx.LogPath).1"
        'plausibility.log' = $script:Ctx.PlausibilityLog
    }
    # The GUI's error log is per user; only a run from the user's own (elevated) session finds it.
    if ($env:APPDATA) { $copies['gui.log'] = Join-Path $env:APPDATA 'linfan\logs\gui.log' }
    foreach ($name in $copies.Keys) {
        $src = $copies[$name]
        if (Test-Path -LiteralPath $src) { [IO.File]::WriteAllText((Join-Path $dir $name), (Read-Shared $src), (New-Object Text.UTF8Encoding($false))) }
    }
    try { [void](Invoke-Cli 'list' 'diagnosis\list') } catch { "list failed: $($_.Exception.Message)" | Set-Content -LiteralPath (Join-Path $dir 'list.txt') }
    $svc = @()
    $svc += (Invoke-Sc @('qc', $script:ServiceName)).Output
    $svc += (Invoke-Sc @('qfailure', $script:ServiceName)).Output
    $svc += (Invoke-Sc @('qfailureflag', $script:ServiceName)).Output
    $svc += "registry: $(Format-ServiceSettings (Get-ServiceSettings))"
    $svc += "service: $((Get-ServiceInfo) | Out-String)"
    $svc += "markers: $((Get-Markers | ForEach-Object Name) -join ', ')"
    $svc += "boot id: $(Get-BootId), boot type: $(Get-BootType), last boot: $((Get-CimInstance Win32_OperatingSystem).LastBootUpTime)"
    $svc | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $dir 'service.txt')
    $since = (Get-Date).AddDays(-1)
    Get-ScmEvents $since | ForEach-Object { "{0} {1} {2}" -f $_.TimeCreated.ToString('s'), $_.Id, ($_.Message -replace '\s+', ' ') } |
        Set-Content -Encoding UTF8 -LiteralPath (Join-Path $dir 'scm-events.txt')
}

function Get-Overall($Results) {
    $s = @($Results | ForEach-Object status)
    if ($s -contains 'FAIL') { return 'FAIL' }
    if ($s -contains 'MANUAL') { return 'MANUAL' }
    'PASS'
}

function Write-Summary([string]$Variant, [string]$StartedAt) {
    $results = @($script:Results)
    $gate = @($results | Where-Object { $_.id -eq 'postreset.verdict' } | Select-Object -Last 1)
    $gateStatus = 'NOT RUN'
    if ($gate.Count) { $gateStatus = $gate[0].status }
    $summary = [ordered]@{
        tool          = 'linfan-live-checks-windows'
        schema        = 1
        computer      = $env:COMPUTERNAME
        variant       = $Variant
        startedAt     = $StartedAt
        finishedAt    = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss')
        daemonVersion = (Get-FileVersion $script:Ctx.DaemonExe)
        guiVersion    = (Get-FileVersion $script:Ctx.GuiExe)
        overall       = (Get-Overall $results)
        postReset     = $gateStatus
        checks        = $results
    }
    ConvertTo-Json -InputObject $summary -Depth 5 | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $script:RunDir 'summary.json')

    $md = @()
    $md += "# LinFan live checks - $($summary.computer)"
    $md += ''
    $md += "- Variant: $Variant"
    $md += "- Started: $StartedAt, finished: $($summary.finishedAt)"
    $md += "- Service: $($summary.daemonVersion), GUI: $($summary.guiVersion)"
    $md += "- **Overall: $($summary.overall)** (FAIL if any check failed, MANUAL if a human must judge one)"
    $md += "- **Post-reset gate: $gateStatus**"
    $md += ''
    $md += '| Status | Check | What | Evidence |'
    $md += '|---|---|---|---|'
    foreach ($r in $results) {
        $ev = ($r.evidence -replace '\|', '/' -replace "`r?`n", ' ')
        $md += "| $($r.status) | $($r.id) | $($r.title -replace '\|', '/') | $ev |"
    }
    $md | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $script:RunDir 'summary.md')
    $summary.overall
}

function Get-FileVersion([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    (Get-Item -LiteralPath $Path).VersionInfo.ProductVersion
}

function Complete-Run([string]$Variant, [string]$StartedAt) {
    $overall = Write-Summary $Variant $StartedAt
    try { Stop-Transcript | Out-Null } catch { }
    $zip = "$script:RunDir.zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $script:RunDir '*') -DestinationPath $zip
    Write-Host ''
    Write-Host "Overall: $overall" -ForegroundColor White
    Write-Host "Results: $script:RunDir" -ForegroundColor White
    Write-Host "Zip:     $zip" -ForegroundColor White
}
