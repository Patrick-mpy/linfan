<#
.SYNOPSIS
    Hardware-only release checks of LinFan on a Windows machine with LinFan installed, unattended. Leaves one result
    folder and a zip with summary.md / summary.json.

.DESCRIPTION
    Phase Run (default), from an elevated Windows PowerShell:
      1. service health (versions, service state and settings, the log since the last start, restore markers, IPC)
      2. hand-back: RPM trace across Stop-Service / Start-Service; its stopped phase is the BIOS baseline
      3. with -Reboot Restart|Shutdown: post-reset - one mainboard fan is held at ~90 % over IPC (every other fan at full
         speed), the service is killed and the PC reboots; a one-shot SYSTEM task reads the fans after the boot before
         LinFan starts, puts the service back and finishes the run (see README.md)
      4. diagnosis bundle, summary, zip
    Phase AfterBoot is what the scheduled task runs. Phase Restore is the emergency switch: service settings back to the
    installer's, restore marker when an unfinished run killed the service without a PASS, service started, task removed
    once the service runs as installed; an unfinished run gets its summary and zip.

    Results: C:\Users\Public\linfan-live-checks\<timestamp>\ and <timestamp>.zip next to it.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\live-checks\windows\Invoke-LiveChecks.ps1
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\live-checks\windows\Invoke-LiveChecks.ps1 -Reboot Restart
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\live-checks\windows\Invoke-LiveChecks.ps1 -Reboot Shutdown
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\live-checks\windows\Invoke-LiveChecks.ps1 -Phase Restore
#>
# SPDX-License-Identifier: GPL-3.0-or-later
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [ValidateSet('Run', 'AfterBoot', 'Restore')][string]$Phase = 'Run',
    [ValidateSet('None', 'Restart', 'Shutdown')][string]$Reboot = 'None',
    # AfterBoot: the run folder the prepare phase wrote. Restore: optional, the pending run's folder by default.
    [string]$RunDir,
    # Seconds the service stays stopped in the hand-back measurement; the BIOS curve needs them to settle.
    [ValidateRange(30, 600)][int]$StoppedSec = 60,
    [string]$OutRoot
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'LiveChecks.Common.ps1')
. (Join-Path $PSScriptRoot 'LiveChecks.Pipe.ps1')
. (Join-Path $PSScriptRoot 'LiveChecks.Health.ps1')
. (Join-Path $PSScriptRoot 'LiveChecks.HandBack.ps1')
. (Join-Path $PSScriptRoot 'LiveChecks.PostReset.ps1')

# The same folder for the user's run and the SYSTEM task (whose environment may lack PUBLIC).
if (-not $OutRoot) {
    $public = $env:PUBLIC
    if (-not $public) { $public = Join-Path $env:SystemDrive 'Users\Public' }
    $OutRoot = Join-Path $public 'linfan-live-checks'
}
Initialize-Context

# Both phases below put the service back first (settings, marker when due, start) and log only afterwards: nothing that
# can throw runs before the recovery.

if ($Phase -eq 'Restore') {
    Write-Host 'Restoring the LinFan service settings and starting the service.' -ForegroundColor Yellow
    $state = $null
    $known = $false
    try {
        if (-not $RunDir) { $p = Get-PendingRun; if ($p) { $RunDir = $p.RunDir } }
        if ($RunDir) { $known = $true; $script:RunDir = $RunDir; $state = Read-State }
    }
    catch { Write-Host "  could not read the unfinished run: $($_.Exception.Message)" -ForegroundColor Red }
    # A kill of an unfinished run without a PASS: plant the marker. Unknown state of a known run counts as a kill.
    $plant = $known -and (Test-MarkerDue $state)
    $mark = $null
    try { $mark = Get-LogMark } catch { }
    $rec = Invoke-ServiceRecovery -PlantMarker $plant

    # Logging. Into the run folder only while that run is unfinished; it then gets its summary and zip.
    $finish = $known -and $state -and $state.Phase -ne 'done' -and -not (Test-Path -LiteralPath "$RunDir.zip")
    if ($finish) {
        try { Start-Transcript -Path (Join-Path $RunDir 'transcript-restore.txt') -Append | Out-Null } catch { }
        try { Import-Results } catch { $finish = $false; $script:RunDir = $null } # never overwrite results it could not read
        $script:StartedAt = $state.StartedAt
    }
    else { $script:RunDir = $null }
    $back = Complete-ServiceRecovery $rec 'by -Phase Restore'
    if ($rec.Running -and -not $rec.WasRunning -and $mark) { Add-StartChecks $mark ([bool]($rec.PlantMarker -and $rec.Marker)) }
    if ($finish) {
        if (-not (@($script:Results | Where-Object { $_.id -eq 'postreset.verdict' -and $_.status -ne 'SKIP' }).Count)) {
            Add-Check 'postreset.verdict' 'MANUAL' 'post-reset' 'ended by -Phase Restore before a verdict'
        }
        try {
            Set-StateValue $state 'Phase' 'done'
            if (-not ($state.PSObject.Properties['Verdict'] -and $state.Verdict)) { Set-StateValue $state 'Verdict' 'MANUAL' }
            Write-State $state
        }
        catch { }
        try { Save-DiagnosisBundle } catch { Add-Check 'bundle.error' 'FAIL' 'diagnosis bundle written' $_.Exception.Message }
        Complete-Run "post-reset $($state.Variant) (ended by -Phase Restore)" $script:StartedAt
    }
    if (-not $back) { exit 1 }
    return
}

if ($Phase -eq 'AfterBoot') {
    # In a script the parameter $RunDir and $script:RunDir (where results go) are one variable: keep the argument before
    # results are switched off, or the phase loses the folder it was started for.
    $runFolder = $RunDir
    $script:RunDir = $null
    $result = $null
    $state = $null
    $failure = $null
    $failureDetail = ''
    $mark = $null
    $rec = $null
    # The Run phase holds the lock from the task registration to the end of its own recovery: a dead-man trigger in
    # that boot waits for it instead of restoring next to it. Bounded - the recovery must not depend on the lock.
    $lock = Enter-RunLock 180
    try {
        if (-not $runFolder) { throw '-RunDir is required for -Phase AfterBoot.' }
        # The Run phase made and protected it; here it is only refused when a link took its place. Not protected again:
        # an ACL write that failed would end the phase before anything is recorded.
        $dir = Get-Item -LiteralPath $runFolder -Force
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$runFolder is a link or junction - refusing to use it." }
        # The transcript is a convenience; the results are written either way.
        try { Start-Transcript -Path (Join-Path $runFolder 'transcript-afterboot.txt') -Append | Out-Null } catch { }
        $script:RunDir = $runFolder
        Import-Results
        $state = Read-State
        if ($state) { $script:StartedAt = $state.StartedAt }
        $result = Invoke-PostResetAfterBoot
        $state = $result.State
    }
    catch {
        $failure = $_.Exception.Message
        $failureDetail = "$(Get-Date -Format s) $($_ | Out-String)`r`n$($_.ScriptStackTrace)"
    }
    finally {
        # Without a result the state decides; without a state the marker is planted (the safe direction).
        $plant = $true
        if ($result) { $plant = [bool]$result.MarkerDue }
        elseif ($state) { $plant = Test-MarkerDue $state }
        try { $mark = Get-LogMark } catch { }
        $rec = Invoke-ServiceRecovery -PlantMarker $plant
    }

    $done = $result -and $result.Done
    # A second trigger of a finished run only recovers; its lines go to the transcript, not into the finished results.
    if ($done -or -not $state) { $script:RunDir = $null }
    if ($failure) {
        Add-Check 'afterboot.error' 'FAIL' 'after-boot phase ran through' $failure
        # A task has no console: with no results to add it to, the error would be lost. Kept next to the runner and, if
        # it can be written, in the run folder.
        foreach ($dir in @($script:Ctx.StateRoot, $runFolder)) {
            if ($dir) { try { Add-Content -Encoding UTF8 -LiteralPath (Join-Path $dir 'afterboot-error.txt') -Value $failureDetail } catch { } }
        }
    }
    if (-not $lock.Acquired) { Add-Check 'afterboot.lock' 'INFO' 'the run lock was not free within 180 s - recovered anyway' $lock.Why }
    $back = Complete-ServiceRecovery $rec 'after the boot'
    $planted = [bool]($rec.PlantMarker -and $rec.Marker)
    if ($rec.Running -and -not $rec.WasRunning -and $mark) { Add-StartChecks $mark $planted }
    if ($done -or -not $state) {
        Exit-RunLock $lock
        try { Stop-Transcript | Out-Null } catch { }
        if (-not $back) { exit 1 }
        return
    }
    try { Set-StateValue $state 'Phase' 'done'; Write-State $state } catch { Add-Check 'afterboot.state' 'FAIL' 'run state marked done' $_.Exception.Message }
    try { Invoke-ServiceHealth 'afterboot.health' -PlantedMarker:$planted } catch { Add-Check 'afterboot.health.error' 'FAIL' 'health checks ran through' $_.Exception.Message }
    try { Save-DiagnosisBundle } catch { Add-Check 'bundle.error' 'FAIL' 'diagnosis bundle written' $_.Exception.Message }
    Exit-RunLock $lock
    Complete-Run "post-reset $($state.Variant)" $script:StartedAt
    return
}

# ---------------------------------------------------------------- Run

if ($Reboot -ne 'None') {
    $pending = Get-PendingRun
    if ($pending) {
        throw "An earlier post-reset run is not finished ($($pending.RunDir)). Let its after-boot task run, or end it with -Phase Restore."
    }
    # A pending update could turn the reboot into a long update run while a fan is frozen.
    $why = @(Get-PendingReboot)
    if ($why.Count) { throw "Windows waits for a reboot ($($why -join ', ')). Reboot first, then run again." }
}
New-ProtectedFolder $OutRoot
$script:StartedAt = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss')
$script:RunDir = Join-Path $OutRoot (Get-Date -Format 'yyyyMMdd-HHmmss')
New-ProtectedFolder $script:RunDir
Start-Transcript -Path (Join-Path $script:RunDir 'transcript-run.txt') | Out-Null
Write-Host "LinFan live checks - $env:COMPUTERNAME - $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') - variant: $Reboot" -ForegroundColor White
Write-Host "Service binary: $($script:Ctx.DaemonExe)"
if ($Reboot -ne 'None') {
    Write-Host ''
    Write-Host "This run ends with a $($Reboot.ToLower()) of the PC (forced: unsaved work in open programs is lost)." -ForegroundColor Magenta
    if ($Reboot -eq 'Shutdown') { Write-Host 'After the shutdown, power the PC on again (keep it plugged in).' -ForegroundColor Magenta }
    Write-Host 'Quit the LinFan GUI completely (tray icon too) and leave this window alone until the reboot.' -ForegroundColor Magenta
    Write-Host 'Ctrl+C within 15 s aborts.' -ForegroundColor Magenta
    Start-Sleep -Seconds 15
    Add-PendingRenameCheck
}

try {
    if (-not $script:Ctx.ServiceRegistered) { throw 'The LinFan service is not registered - install LinFan first.' }
    Invoke-ServiceHealth 'health'
    $baseline = Invoke-HandBack -StoppedSec $StoppedSec
    if ($Reboot -ne 'None') {
        Save-DiagnosisBundle # the state before the reboot; the after-boot phase writes it again
        Invoke-PostResetPrepare -Reboot $Reboot -Baseline $baseline
    }
    else {
        Add-Check 'postreset.verdict' 'SKIP' 'post-reset' 'not requested (-Reboot Restart or -Reboot Shutdown runs it)'
    }
}
catch { Add-Check 'run.error' 'FAIL' 'the checks ran through' $_.Exception.Message }
try { Save-DiagnosisBundle } catch { Add-Check 'bundle.error' 'FAIL' 'diagnosis bundle written' $_.Exception.Message }
Complete-Run $Reboot $script:StartedAt
