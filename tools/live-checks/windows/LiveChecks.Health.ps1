# SPDX-License-Identifier: GPL-3.0-or-later
# Service health: versions, service state and settings, the log since the last start, restore markers, one snapshot over
# IPC. Read-only. Dot-sourced; functions only.

# -PlantedMarker: the post-reset run planted lhm-restore.0.0.marker on purpose, so that marker and the untrusted warning
# are expected here.
function Invoke-ServiceHealth([string]$Prefix = 'health', [switch]$PlantedMarker) {
    Step 'Service health'
    $daemonVer = Get-FileVersion $script:Ctx.DaemonExe
    $guiVer = Get-FileVersion $script:Ctx.GuiExe
    if (-not $daemonVer) { Add-Check "$Prefix.version" 'FAIL' 'service and GUI binaries installed' "not found: $($script:Ctx.DaemonExe)"; return }
    if ($daemonVer -eq $guiVer) { Add-Check "$Prefix.version" 'PASS' 'service and GUI have the same version' $daemonVer }
    else { Add-Check "$Prefix.version" 'FAIL' 'service and GUI have the same version' "service $daemonVer, GUI $guiVer" }

    $info = Get-ServiceInfo
    if (-not $info) { Add-Check "$Prefix.service.running" 'FAIL' 'service registered and running' 'service LinFan not registered'; return }
    if ($info.State -eq 'Running') { Add-Check "$Prefix.service.running" 'PASS' 'service registered and running' "pid $($info.ProcessId), $($info.PathName)" }
    else { Add-Check "$Prefix.service.running" 'FAIL' 'service registered and running' "state $($info.State)" }

    $s = Get-ServiceSettings
    if ($s.Start -eq 2) { Add-Check "$Prefix.service.start-type" 'PASS' 'start type automatic' (Format-ServiceSettings $s) }
    else { Add-Check "$Prefix.service.start-type" 'FAIL' 'start type automatic' (Format-ServiceSettings $s) }
    if (Test-CanonicalSettings $s) { Add-Check "$Prefix.service.failure-actions" 'PASS' 'failure actions: 3x restart after 3000 ms, reset 60 s, failure flag on' (Format-ServiceSettings $s) }
    else { Add-Check "$Prefix.service.failure-actions" 'FAIL' 'failure actions: 3x restart after 3000 ms, reset 60 s, failure flag on' (Format-ServiceSettings $s) }

    Add-LogChecks $Prefix (Get-LogSinceLastStart) -UntrustedExpected:$PlantedMarker

    # One marker of this boot, the service's own (lhm-restore.<pid>.<startTicks>.marker): no other process of this boot
    # wrote fans. Markers of earlier boots do not count for trust (the service deletes them only when it finds no marker
    # of this boot first, so a killed process's marker can outlive one boot); they are listed.
    $bootNow = $null
    try { $bootNow = Get-BootId } catch { }
    $markers = @()
    $oldBoots = @()
    foreach ($m in Get-Markers) {
        $b = Get-MarkerBootId $m.FullName
        # Unreadable on either side counts as this boot, as in the service.
        if ($null -eq $b -or $null -eq $bootNow -or $b -eq $bootNow) { $markers += $m.Name } else { $oldBoots += "$($m.Name) (boot $b)" }
    }
    if ($oldBoots.Count) { Add-Check "$Prefix.markers.old-boot" 'INFO' "restore marker(s) of earlier boots (this boot: $bootNow)" ($oldBoots -join ', ') }
    $own = @($markers | Where-Object { $_ -match "^lhm-restore\.$($info.ProcessId)\." })
    $expected = 1
    if ($PlantedMarker -and $markers -contains $script:PlantedMarkerName) { $expected = 2 }
    if ($markers.Count -eq $expected -and $own.Count -eq 1) { Add-Check "$Prefix.markers" 'PASS' "the service's own restore marker$(if ($expected -eq 2) { ' and the planted one' }), no other" ($markers -join ', ') }
    elseif ($info.State -ne 'Running' -and $markers.Count -eq 0) { Add-Check "$Prefix.markers" 'INFO' 'no restore marker (service not running)' }
    else { Add-Check "$Prefix.markers" 'FAIL' 'exactly one restore marker of this boot, the service''s own' "pid $($info.ProcessId); markers: $($markers -join ', ')" }

    $boot = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime
    $crashes = @(Get-ScmEvents $boot | Where-Object { $_.Id -in 7031, 7034 })
    $ev = @($crashes | ForEach-Object { "$($_.Id)@$($_.TimeCreated.ToString('HH:mm:ss'))" }) -join ', '
    if ($crashes.Count) { Add-Check "$Prefix.scm.crashes" 'INFO' "$($crashes.Count) unexpected service end(s) this boot (7031/7034; a run of these checks kills the service once)" $ev }
    else { Add-Check "$Prefix.scm.crashes" 'INFO' 'no unexpected service end this boot' }

    if ($info.State -eq 'Running') { Test-PipeSnapshot $Prefix $daemonVer }
}

# Connects, reads one snapshot, disconnects. Sends no command but configOnChange (protocol only).
function Test-PipeSnapshot([string]$Prefix, [string]$DaemonVer) {
    $conn = $null
    try {
        $conn = Open-LinFanPipe
        $snap = Read-PipeSnapshot $conn 5000
        if (-not $snap) { Add-Check "$Prefix.ipc.snapshot" 'FAIL' 'a snapshot over IPC within 5 s'; return }
        $ok = ($snap.status -eq 'Active') -and (-not $snap.dryRun) -and ($snap.daemonVersion -eq $DaemonVer) -and (-not (Test-SnapshotFailSafe $snap))
        $ev = "status=$($snap.status) dryRun=$($snap.dryRun) version=$($snap.daemonVersion) failSafe=$($snap.failSafe) " +
            "fans=$(@($snap.fans).Count) hottest=$($snap.hottestTempC) limit=$($snap.failSafeTempC)"
        if ($ok) { Add-Check "$Prefix.ipc.snapshot" 'PASS' 'IPC snapshot: active, not dry run, same version, no fail-safe' $ev }
        else { Add-Check "$Prefix.ipc.snapshot" 'FAIL' 'IPC snapshot: active, not dry run, same version, no fail-safe' $ev }
        $fans = @($snap.fans | ForEach-Object { "$($_.id) '$($_.name)' rpm=$([math]::Round([double]$_.rpm)) pwm=$($_.pwm) $($_.controlState)" })
        Add-Check "$Prefix.ipc.fans" 'INFO' 'fans as the service sees them' ($fans -join ' | ')
    }
    catch { Add-Check "$Prefix.ipc.snapshot" 'FAIL' 'a snapshot over IPC within 5 s' $_.Exception.Message }
    finally { Close-LinFanPipe $conn }
}
