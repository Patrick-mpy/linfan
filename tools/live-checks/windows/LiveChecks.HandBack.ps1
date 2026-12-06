# SPDX-License-Identifier: GPL-3.0-or-later
# Hand-back: every fan's RPM once a second across Stop-Service / Start-Service (the read-only CLI 'monitor' records it).
# The stop must hand the fans back cleanly (RestoreDefaults line, no marker left); the RPM trace itself is information.
# The last seconds of the stopped phase are each fan's speed on its BIOS curve: the post-reset baseline.
# Dot-sourced; functions only.

function Start-Monitor([string]$Name) {
    $out = Join-Path $script:RunDir "$Name.txt"
    $p = Start-Process -FilePath $script:Ctx.DaemonExe -ArgumentList 'monitor' -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput $out -RedirectStandardError "$out.err"
    [pscustomobject]@{ Process = $p; File = $out }
}

function Stop-Monitor($Monitor) {
    if ($Monitor -and -not $Monitor.Process.HasExited) { Stop-Process -Id $Monitor.Process.Id -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Milliseconds 300
}

# Pure: monitor output -> one row per second. The monitor prints a "-- HH:mm:ss --" header, then the temperatures, then
# one "  <name> <value> RPM" line per speed sensor in discovery order - names only. $SpeedIds (from 'list', same
# discovery order) names the columns by id when the counts agree; otherwise the sensor names are the columns.
function ConvertFrom-MonitorOutput($Lines, $SpeedIds) {
    $rows = New-Object System.Collections.ArrayList
    $row = $null
    $i = 0
    foreach ($line in $Lines) {
        if ($line -match '(\d\d:\d\d:\d\d)\s') {
            if ($row) { [void]$rows.Add($row) }
            $row = [ordered]@{ Time = $Matches[1] }
            $i = 0
        }
        elseif ($row -and $line -match '^\s+(.*?)\s+(-?\d+(?:\.\d+)?|n/a)\s*RPM\s*$') {
            $value = $null
            if ($Matches[2] -ne 'n/a') { $value = [double]::Parse($Matches[2], [Globalization.CultureInfo]::InvariantCulture) }
            $row["#$i|$($Matches[1].Trim())"] = $value
            $i++
        }
    }
    if ($row) { [void]$rows.Add($row) }
    # Columns: by id when every row has as many speed lines as 'list' had, else by name (#index keeps duplicates apart).
    $byId = $SpeedIds -and @($rows | Where-Object { ($_.Keys.Count - 1) -ne @($SpeedIds).Count }).Count -eq 0
    foreach ($r in $rows) {
        foreach ($k in @($r.Keys | Where-Object { $_ -ne 'Time' })) {
            $idx = [int]($k.Split('|')[0].TrimStart('#'))
            $col = $k.Substring($k.IndexOf('|') + 1)
            if ($byId) { $col = @($SpeedIds)[$idx] }
            $v = $r[$k]
            $r.Remove($k)
            $r[$col] = $v
        }
    }
    , $rows
}

# Numbers with a decimal point whatever the machine's culture, so every machine's CSV reads the same.
function Export-InvariantCsv($Rows, [string]$Path) {
    $inv = [Globalization.CultureInfo]::InvariantCulture
    $Rows | ForEach-Object {
        $o = [ordered]@{}
        foreach ($k in $_.Keys) {
            $v = $_[$k]
            if ($v -is [double]) { $v = $v.ToString($inv) }
            $o[$k] = $v
        }
        [pscustomobject]$o
    } | Export-Csv -NoTypeInformation -Delimiter ';' -Encoding UTF8 -Path $Path
}

# Pure: per sensor, the peak after the stop and when it settled (stays within 10 % / 100 RPM of the final value).
function Get-SettleReport($Rows, [datetime]$StopAt) {
    $stopped = @($Rows | Where-Object { $_.Phase -eq 'stopped' })
    if ($stopped.Count -lt 5) { return @() }
    $cols = @($stopped[0].Keys | Where-Object { $_ -notin 'Time', 'Phase' })
    foreach ($c in $cols) {
        $series = @($stopped | ForEach-Object { $_[$c] })
        $final = Get-Median ($series | Select-Object -Last ([math]::Min(10, $series.Count)))
        if ($null -eq $final) { continue }
        $peak = ($series | Where-Object { $null -ne $_ } | Measure-Object -Maximum).Maximum
        $tol = [math]::Max(100, 0.1 * $final)
        $settleIdx = 0
        for ($i = $series.Count - 1; $i -ge 0; $i--) {
            if ($null -eq $series[$i] -or [math]::Abs($series[$i] - $final) -gt $tol) { $settleIdx = $i + 1; break }
        }
        $running = Get-Median (@($Rows | Where-Object { $_.Phase -eq 'running' } | ForEach-Object { $_[$c] }))
        $settleSec = $null
        if ($settleIdx -lt $stopped.Count) {
            $t = [datetime]::ParseExact($stopped[$settleIdx].Time, 'HH:mm:ss', $null)
            $settleSec = [math]::Max(0, [math]::Round(($t.TimeOfDay - $StopAt.TimeOfDay).TotalSeconds))
        }
        [pscustomobject]@{ Sensor = $c; Running = $running; Peak = $peak; Final = $final; SettleSec = $settleSec }
    }
}

# Returns the BIOS baseline: speed sensor id -> RPM (mean of two 'list' reads at the end of the stopped phase).
function Invoke-HandBack([int]$BeforeSec = 8, [int]$StoppedSec = 60, [int]$AfterSec = 15) {
    Step "Hand-back: RPM trace across Stop-Service ($StoppedSec s stopped) and Start-Service"
    $info = Get-ServiceInfo
    if (-not $info -or $info.State -ne 'Running') { Add-Check 'handback' 'SKIP' 'hand-back measurement' 'the service is not running'; return $null }
    $baseline = $null
    $mon = $null
    try {
        $before = Get-FanList 'handback-list-running'
        $speedIds = @($before.Speeds.Keys)
        $mon = Start-Monitor 'handback-monitor-1'
        Start-Sleep -Seconds $BeforeSec

        $mark = Get-LogMark
        $stopAt = Get-Date
        Stop-Service -Name $script:ServiceName
        (Get-Service -Name $script:ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
        $stopLines = @()
        $ok = Wait-Until { $script:hbLines = Get-LogSince $mark; (Select-Matching $script:hbLines $script:ReStopped).Count -gt 0 } 10
        $stopLines = $script:hbLines
        if ($ok -and -not (Select-Matching $stopLines $script:ReRestoreBad).Count) {
            Add-Check 'handback.stop.restore' 'PASS' 'Stop-Service hands every fan back (stop line, no restore problem)' (Format-Lines (Select-Matching $stopLines $script:ReStopped) 1)
        }
        else {
            Add-Check 'handback.stop.restore' 'FAIL' 'Stop-Service hands every fan back (stop line, no restore problem)' (Format-Lines (Select-Matching $stopLines "RestoreDefaults|ControlLoop stopped|$script:ReRestoreBad") 4)
        }
        if (Wait-Until { (Get-Markers).Count -eq 0 } 10) { Add-Check 'handback.stop.marker' 'PASS' 'no restore marker left after the stop (trusted hand-back)' }
        else { Add-Check 'handback.stop.marker' 'FAIL' 'no restore marker left after the stop (trusted hand-back)' ((Get-Markers | ForEach-Object Name) -join ', ') }

        $wait = $StoppedSec - ((Get-Date) - $stopAt).TotalSeconds
        if ($wait -gt 0) { Start-Sleep -Seconds ([int][math]::Ceiling($wait)) }
        Stop-Monitor $mon
        $b1 = Get-FanList 'handback-baseline-1'
        $b2 = Get-FanList 'handback-baseline-2'
        $baseline = @{}
        foreach ($id in $b1.Speeds.Keys) {
            $v = @($b1.Speeds[$id].Rpm)
            if ($b2.Speeds.Contains($id)) { $v += $b2.Speeds[$id].Rpm }
            $m = Get-Median $v
            if ($null -ne $m) { $baseline[$id] = $m }
        }
        Add-Check 'handback.baseline' 'INFO' "BIOS-curve RPM $StoppedSec s after the stop (post-reset baseline)" (($baseline.Keys | Sort-Object | ForEach-Object { "$_=$([math]::Round($baseline[$_]))" }) -join ', ')

        $mon = Start-Monitor 'handback-monitor-2'
        $mark2 = Get-LogMark
        $startAt = Get-Date
        Start-Service -Name $script:ServiceName
        $serving = Wait-Until { (Select-Matching (Get-LogSince $mark2) $script:ReRunning).Count -gt 0 } 60 1000
        Start-Sleep -Seconds $AfterSec
        Stop-Monitor $mon
        $mon = $null
        if ($serving) { Add-Check 'handback.restart' 'PASS' 'service serves again after Start-Service' }
        else { Add-Check 'handback.restart' 'FAIL' 'service serves again after Start-Service' 'no ControlLoop running line within 60 s' }
        Add-LogChecks 'handback.restart' (Get-LogSince $mark2)

        $lines = @(Get-Content -LiteralPath (Join-Path $script:RunDir 'handback-monitor-1.txt') -Encoding UTF8 -ErrorAction SilentlyContinue)
        $lines += @(Get-Content -LiteralPath (Join-Path $script:RunDir 'handback-monitor-2.txt') -Encoding UTF8 -ErrorAction SilentlyContinue)
        $rows = ConvertFrom-MonitorOutput $lines $speedIds
        foreach ($r in $rows) {
            $t = [datetime]::ParseExact($r.Time, 'HH:mm:ss', $null).TimeOfDay
            $phase = 'restarted'
            if ($t -lt $stopAt.TimeOfDay) { $phase = 'running' } elseif ($t -lt $startAt.TimeOfDay) { $phase = 'stopped' }
            $r.Insert(1, 'Phase', $phase)
        }
        $csv = Join-Path $script:RunDir 'handback-rpm.csv'
        Export-InvariantCsv $rows $csv
        foreach ($s in (Get-SettleReport $rows $stopAt)) {
            $name = $s.Sensor
            if ($before.Speeds.Contains($s.Sensor)) { $name = "$($s.Sensor) '$($before.Speeds[$s.Sensor].Name)'" }
            Add-Check "handback.trace.$($s.Sensor)" 'INFO' "hand-back trace of $name" `
            ("running ~$([math]::Round([double]$s.Running)) RPM; after the stop peak $([math]::Round($s.Peak)), settles at ~$([math]::Round($s.Final)) RPM after $($s.SettleSec) s")
        }
        Add-Check 'handback.csv' 'INFO' 'RPM trace, one row per second' $csv
    }
    catch {
        Add-Check 'handback.error' 'FAIL' 'hand-back measurement ran through' $_.Exception.Message
    }
    finally {
        Stop-Monitor $mon
        $now = Get-ServiceInfo
        if ($now -and $now.State -ne 'Running') {
            # A stop still under way must finish first, or Start-Service fails on a service in StopPending.
            try { (Get-Service -Name $script:ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60)) } catch { }
            try { Start-Service -Name $script:ServiceName } catch { }
            if (Wait-Until { (Get-Service -Name $script:ServiceName).Status -eq 'Running' } 30) {
                Add-Check 'handback.cleanup' 'INFO' 'service started again after an interrupted hand-back measurement'
            }
            else {
                Add-Check 'handback.cleanup' 'FAIL' 'service started again after an interrupted hand-back measurement' "state $((Get-Service -Name $script:ServiceName).Status)"
            }
        }
    }
    $baseline
}
