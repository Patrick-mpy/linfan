#requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs LinFan as a Windows service (daemon, LocalSystem) + GUI Start-menu entry.

.DESCRIPTION
  Counterpart to packaging/install.sh. Expects a FINISHED self-contained win-x64 build (subfolder
  App\ with the daemon and the GUI on one shared runtime) - nothing is built on the target PC: no
  .NET SDK needed, the runtime is inside the build. Produce the build with bash (Linux, or Git Bash):

    bash packaging/publish-bin.sh artifacts/LinFan-win-x64/App "" win-x64

  Call from a PowerShell started as administrator:
    .\Install-LinFan.ps1                      # source: the release ZIP this script came in
    .\Install-LinFan.ps1 -Source C:\path\to\build

  Without -Source the build is taken from next to this script (App\, the release ZIP layout) or,
  in a repo checkout, from ..\..\artifacts\LinFan-win-x64 - never from anywhere else.

.NOTES
  The service runs as LocalSystem - writing PWM via LibreHardwareMonitor/PawnIO needs admin.
  The GUI runs as a normal user and connects over the named pipe \\.\pipe\linfan; access to it is
  restricted to the local group "LinFan Users", which this script creates and adds the GUI user to
  (counterpart to the 'linfan' socket group on Linux - needs a re-login to take effect).
  The configuration lives machine-wide under %ProgramData%\linfan (daemon = sole writer).
  -InstallerManaged is set by the Inno Setup installer: files + shortcut are then managed by Inno,
  this script only registers the service.
#>
[CmdletBinding()]
param(
    [string]$Source,
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'LinFan'),
    [switch]$InstallerManaged,
    # Set by the Inno installer: path of a marker file to write when the GUI user was NEWLY added to
    # the IPC group (re-login pending). Inno's NeedRestart() checks it and offers a restart instead
    # of the "Launch LinFan" checkbox, which could not connect with the pre-add token anyway.
    [string]$ReloginMarker
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'LinFan'
$DisplayName = 'LinFan Fan Control'
# Local group the daemon's named-pipe DACL grants access to (must match DefaultAllowedGroup in
# src/LinFan.Ipc/Transport/NamedPipeServerTransport.cs).
$IpcGroup = 'LinFan Users'

$daemonExe = Join-Path $InstallDir 'App\LinFan.Daemon.exe'
$appExe = Join-Path $InstallDir 'App\LinFan.App.exe'

# --- Check the source (manual mode only; Inno has already placed the files) ---
if (-not $InstallerManaged) {
    if (-not $Source) {
        # Only two places qualify: the release ZIP (script next to App\) or a repo checkout.
        # A bare ..\..\artifacts used to resolve to C:\artifacts\... when the ZIP was unpacked directly
        # under C:\ - a folder any user may create, whose content would then run as LocalSystem.
        $repoRoot = Join-Path $PSScriptRoot '..\..'
        if (Test-Path (Join-Path $PSScriptRoot 'App')) {
            $Source = $PSScriptRoot
        }
        elseif (Test-Path (Join-Path $repoRoot 'LinFan.sln')) {
            $Source = Join-Path $repoRoot 'artifacts\LinFan-win-x64'
        }
        else {
            throw "No build next to this script and no repo checkout around it - pass -Source."
        }
    }
    if (Test-Path -LiteralPath $Source) { $Source = (Resolve-Path -LiteralPath $Source).Path }
    Write-Host "==> source: $Source"

    foreach ($exe in @('LinFan.Daemon.exe', 'LinFan.App.exe')) {
        $p = Join-Path $Source "App\$exe"
        if (-not (Test-Path -LiteralPath $p -PathType Leaf)) {
            throw "No build found: '$p' is missing. Publish first (see the script header)."
        }
    }

    # The source becomes a LocalSystem service: refuse a folder another non-admin account owns.
    $trustedOwners = @(
        'S-1-5-18', 'S-1-5-32-544', [Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
    foreach ($dir in @($Source, (Join-Path $Source 'App'))) {
        $owner = (Get-Acl -LiteralPath $dir).GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($trustedOwners -notcontains $owner) {
            throw ("'$dir' belongs to $owner, not to you or the administrators - refusing to install " +
                'from it. Copy the build to a folder you or the administrators own, or use the Setup.exe.')
        }
    }
}

# A daemon started by hand from this installation (run, set, calibrate - up to 0.5 from Daemon\, now from App\)
# survives the service stop. It is not terminated: a kill skips its restore and leaves the fans on its last manual PWM.
# The service's own process is left out by its PID; reading .Path throws for processes of other accounts.
$servicePid = 0
$serviceInfo = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'" -ErrorAction SilentlyContinue
if ($serviceInfo) { $servicePid = [int]$serviceInfo.ProcessId }
# Mirrored in Uninstall-LinFan.ps1 and linfan.iss (FindHandStartedDaemon) - change all three together. Throws when
# WMI fails, so no caller reads that as "none".
function Get-HandStartedDaemon([string[]]$folders, [int]$excludePid) {
    # Win32_Process names the path of every account's process (Get-Process cannot open SYSTEM's); a prefix compare,
    # because -like would read brackets in the install path as wildcards. A daemon whose path WMI cannot read counts as
    # one from here: it may be.
    @(Get-CimInstance Win32_Process -Filter "Name='LinFan.Daemon.exe'" -ErrorAction Stop | Where-Object {
            $exe = $_.ExecutablePath
            [int]$_.ProcessId -ne $excludePid -and (-not $exe -or @($folders | Where-Object {
                        $exe.StartsWith((Join-Path $InstallDir $_) + '\', [StringComparison]::OrdinalIgnoreCase)
                    }).Count -gt 0)
        })
}

# Manual mode copies into App\ below: a running daemon there would end up on a half-replaced folder. Checked before
# the service stops, so a refusal changes nothing.
if (-not $InstallerManaged) {
    try { $handStarted = @(Get-HandStartedDaemon @('App', 'Daemon') $servicePid) }
    catch {
        throw ("Could not check for a LinFan daemon started by hand ($($_.Exception.Message)). Nothing was changed; " +
            'run the script again.')
    }
    if ($handStarted) {
        $daemon = $handStarted[0]
        if (-not $daemon.ExecutablePath) {
            throw ("A LinFan daemon is running whose path could not be read (PID $($daemon.ProcessId)) - it may run from " +
                "$InstallDir. Stop it and run the script again.")
        }
        throw ("A LinFan daemon started by hand from $InstallDir is still running (PID $($daemon.ProcessId)). " +
            'Stop it (Ctrl+C in its console) and run the script again.')
    }
}

# --- Stop a running service first: overwriting an in-use LinFan.Daemon.exe would abort with a
#     sharing error. The stop ramps the fans cleanly back to hardware auto. The SCM reports Stopped
#     a moment before the process has exited and released its files - wait for that too. ---
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
# Read now: the ServiceController below refreshes its Status while waiting for the stop.
$serviceWasRunning = $existing -and $existing.Status -ne 'Stopped'
if ($serviceWasRunning) {
    Write-Host '==> stopping the existing service (safe upgrade path)'
    Stop-Service -Name $ServiceName -Force
    $existing.WaitForStatus('Stopped', '00:00:30')
}
if ($servicePid -ne 0) {
    Wait-Process -Id $servicePid -Timeout 10 -ErrorAction SilentlyContinue
}

# --- Close a running GUI: it holds App\*.dll, and Windows refuses to overwrite a file in use (the
#     copy below would abort with a sharing violation). Terminate instead of asking it to close: a
#     close request is answered by hiding into the tray, and with unsaved editor changes it opens a
#     modal dialog - a hidden installer run would wait there forever. Terminating is safe: the GUI
#     never writes hardware (the daemon is the sole writer and was just stopped -> fans on hardware
#     auto), only unsaved editor changes are lost, exactly as when the system closes the app.
#     Not needed in Inno mode: the Restart Manager has already closed it (CloseApplications in
#     linfan.iss), and nothing is copied there anyway. ---
$guiWasRunning = $false
if (-not $InstallerManaged) {
    # SilentlyContinue: without it a fresh install with no GUI running would abort right here
    # ($ErrorActionPreference = 'Stop'). Reading .Path throws for processes of other users, hence the
    # try. Only instances from $InstallDir count - a dev GUI from a source tree is left alone.
    $appPattern = Join-Path $InstallDir 'App\*'
    $gui = @(Get-Process -Name 'LinFan.App' -ErrorAction SilentlyContinue |
        Where-Object { try { $_.Path -like $appPattern } catch { $false } })
    if ($gui) {
        $guiWasRunning = $true
        Write-Host '==> closing the running GUI (it holds the files about to be replaced)'
        $gui | Stop-Process -Force
        # Stop-Process returns once the kill was requested; the file handles are only released when the
        # process actually exits. Without this wait the copy races the dying process.
        Wait-Process -InputObject $gui -Timeout 10 -ErrorAction SilentlyContinue
        $stuck = @($gui | Where-Object { -not $_.HasExited })
        if ($stuck) {
            throw ("The running LinFan GUI (PID $($stuck[0].Id)) could not be closed. Close it manually " +
                'and run the script again.')
        }
    }
}

# --- Copy the files (manual mode). The old App\ is moved aside as a whole instead of being overwritten file by file:
#     a file a just-ended process still holds for a moment (live: Avalonia.Base.dll a second after the GUI was killed)
#     makes the move fail before anything was replaced, so it is retried; a copy that fails halfway puts the old folder
#     back. Either way a failure leaves the previous build in place and its service running again, instead of a stopped
#     service on a half-replaced folder. 'rd' does not follow a junction, unlike Windows PowerShell 5.1's Remove-Item. ---
function Restore-PreviousService {
    if ($serviceWasRunning) {
        Write-Host '==> starting the previous service again'
        try { Start-Service -Name $ServiceName }
        catch { Write-Warning "The previous service could not be started again: $($_.Exception.Message)" }
    }
}

if (-not $InstallerManaged) {
    Write-Host "==> copying the build to $InstallDir"
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    $appDir = Join-Path $InstallDir 'App'
    $previousDir = Join-Path $InstallDir 'App.previous'
    if (Test-Path -LiteralPath $previousDir) { & cmd.exe /c rd /s /q "`"$previousDir`"" | Out-Null }
    if (Test-Path -LiteralPath $appDir) {
        $moveError = $null
        foreach ($attempt in 1..20) {
            try { [IO.Directory]::Move($appDir, $previousDir); $moveError = $null; break }
            catch {
                # The IOException itself, not PowerShell's 'Exception calling "Move"' wrapper around it.
                $moveError = if ($_.Exception.InnerException) { $_.Exception.InnerException } else { $_.Exception }
                Start-Sleep -Milliseconds 500
            }
        }
        if ($moveError) {
            Restore-PreviousService
            throw ("'$appDir' is still in use ($($moveError.Message)). Nothing was replaced. Close whatever runs from " +
                'it (an Explorer window, a LinFan process) and run the script again.')
        }
    }
    try {
        Copy-Item -Recurse -Force (Join-Path $Source 'App') $InstallDir
    }
    catch {
        $copyError = $_.Exception.Message
        $putBack = 'The previous build was put back.'
        try {
            if (Test-Path -LiteralPath $appDir) { & cmd.exe /c rd /s /q "`"$appDir`"" | Out-Null }
            if (Test-Path -LiteralPath $previousDir) { [IO.Directory]::Move($previousDir, $appDir) }
        }
        catch {
            $putBack = "Putting the previous build back failed as well ($($_.Exception.Message)): it is in '$previousDir'."
        }
        Restore-PreviousService
        throw "Copying the build failed ($copyError). $putBack"
    }
    if (Test-Path -LiteralPath $previousDir) {
        & cmd.exe /c rd /s /q "`"$previousDir`"" | Out-Null
        if (Test-Path -LiteralPath $previousDir) {
            Write-Warning "'$previousDir' (the replaced build) could not be removed completely - delete it manually."
        }
    }
}

# --- Register the service or update its path ---
# binPath: quotes because of spaces in the path; 'run' starts the generic-host control loop.
if ($existing) {
    Write-Host '==> updating the service'
    # Through WMI, not 'sc.exe config binPath= ...': Windows PowerShell 5.1 hands an argument that starts with a quote to
    # a native program unescaped, so sc.exe saw the path split at its spaces, failed with 1639 and left the old path.
    $change = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'" | Invoke-CimMethod -MethodName Change -Arguments @{
        PathName = "`"$daemonExe`" run"; StartMode = 'Automatic'; StartName = 'LocalSystem'; StartPassword = '' }
    if ($change.ReturnValue -ne 0) {
        throw "Updating the service failed (Win32_Service.Change returned $($change.ReturnValue)) - the service path is unchanged."
    }
}
else {
    Write-Host '==> registering the service (LocalSystem, autostart)'
    New-Service -Name $ServiceName -BinaryPathName "`"$daemonExe`" run" `
        -DisplayName $DisplayName -StartupType Automatic `
        -Description 'Privileged LinFan daemon: control loop + IPC server (named pipe). Writes PWM via LibreHardwareMonitor.' | Out-Null
}

# --- Failure restart, modeled on systemd Restart=on-failure / RestartSec=3. The SCM repeats the last
#     action for every failure past the third ("Subsequent failures"), so a crashing service is restarted
#     every 3 s and never given up; the failure counter is reset after 60 s without a failure.
#     The restart is what ends a hard kill: Windows has no firmware auto-reversion like thinkpad_acpi, so
#     the fans stay at the dead daemon's manual PWM until the next start takes them over. ---
& sc.exe failure $ServiceName reset= 60 actions= restart/3000/restart/3000/restart/3000 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Setting the service's failure restart failed (sc.exe exited with $LASTEXITCODE)." }
# A stop with a non-zero exit code counts as a failure too: the service that waited for a daemon started by hand
# stops with exit code 4 once that one ends, to be started again freshly (EndpointHolderWait in LinFan.Daemon).
& sc.exe failureflag $ServiceName 1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Setting the service's failure flag failed (sc.exe exited with $LASTEXITCODE)." }

# --- Start-menu shortcut for the GUI (in Inno mode this is handled by Inno via [Icons]) ---
if (-not $InstallerManaged) {
    $lnk = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\LinFan.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($lnk)
    $shortcut.TargetPath = $appExe
    $shortcut.WorkingDirectory = (Split-Path $appExe)
    $shortcut.Description = 'LinFan - fan curves, temperatures & speeds'
    $shortcut.Save()
}

# --- IPC access group (counterpart to the 'linfan' socket group in packaging/install.sh) ---
# The daemon restricts the named pipe to members of this group. Without it the pipe only admits
# SYSTEM and the administrators - the fans keep being controlled, but the GUI cannot connect. Must
# happen BEFORE the service starts: the daemon resolves the group once, when it creates the first pipe.
# Nothing here may abort the installation: the service has to run either way.
$needRelogin = $false
$guiUser = $null
try {
    if (-not (Get-LocalGroup -Name $IpcGroup -ErrorAction SilentlyContinue)) {
        Write-Host "==> creating the IPC access group '$IpcGroup'"
        # Windows caps a local group's description at 48 characters - a longer one makes New-LocalGroup
        # fail outright and no group is created at all. Keep this string short.
        New-LocalGroup -Name $IpcGroup -Description 'May connect to the LinFan daemon (IPC pipe).' | Out-Null
    }

    # The GUI user, not the elevating admin: under UAC both are the same account, but with "run as
    # different user" only the interactive console user is the right target (like SUDO_USER on Linux).
    $guiUser = (Get-CimInstance Win32_ComputerSystem -ErrorAction SilentlyContinue).UserName
    if (-not $guiUser) { $guiUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name }

    $members = @(Get-LocalGroupMember -Group $IpcGroup -ErrorAction SilentlyContinue |
        ForEach-Object { $_.Name })
    if ($members -notcontains $guiUser) {
        Write-Host "    adding $guiUser to '$IpcGroup'"
        Add-LocalGroupMember -Group $IpcGroup -Member $guiUser
        $needRelogin = $true
    }
}
catch {
    Write-Warning ("IPC access group '$IpcGroup' could not be set up: $($_.Exception.Message)`n" +
        "The GUI cannot connect to the service until the group exists. " +
        "Create the group manually, add your GUI user, then restart the service.")
}
# Best effort: a marker that cannot be written only costs the installer's restart prompt.
if ($needRelogin -and $ReloginMarker) {
    try { Set-Content -LiteralPath $ReloginMarker -Value '1' -Encoding ascii }
    catch { Write-Warning "The relogin marker could not be written: $($_.Exception.Message)" }
}

# --- Lock down the data folder (config, logs, LHM restore markers). A new folder under %ProgramData%
#     lets every user create files and subfolders in it, and the LocalSystem daemon writes there: a
#     planted config.json.tmp used to be adopted along with its owner, and a planted junction or
#     symlink would redirect the daemon's writes - or this script's icacls, which follows links.
#     Admins and SYSTEM get full control, users read only. Before the service starts, so the daemon
#     never writes into the old, open folder. ---
function Invoke-Icacls {
    & icacls.exe @args | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls $($args -join ' ') exited with $LASTEXITCODE" }
}

function Test-Link($item) { [bool]($item.Attributes -band [IO.FileAttributes]::ReparsePoint) }

# Deletes without following links: .NET removes a link itself, and 'rd /s' never descends into a
# junction - Windows PowerShell 5.1's Remove-Item -Recurse can delete a junction's TARGET content.
function Remove-Entry($item) {
    Write-Warning "removing '$($item.FullName)' from the LinFan data folder (not written by LinFan)"
    if (Test-Link $item) {
        if ($item.PSIsContainer) { [IO.Directory]::Delete($item.FullName) } else { [IO.File]::Delete($item.FullName) }
    }
    elseif ($item.PSIsContainer) { & cmd.exe /c rd /s /q "`"$($item.FullName)`"" | Out-Null }
    else { [IO.File]::Delete($item.FullName) }
}

$dataDir = Join-Path $env:ProgramData 'linfan'
try {
    $existingDir = Get-Item -LiteralPath $dataDir -Force -ErrorAction SilentlyContinue
    if ($existingDir -and ((Test-Link $existingDir) -or -not $existingDir.PSIsContainer)) {
        Remove-Entry $existingDir
    }
    New-Item -ItemType Directory -Force -Path $dataDir | Out-Null

    # Close the folder itself first, without recursing: from here on only admins can add entries,
    # so nothing can be planted between the clean-up below and the recursive pass after it.
    # SIDs, not names: the group names are localized ("Administratoren", "Benutzer").
    Invoke-Icacls $dataDir /setowner '*S-1-5-32-544' /Q
    Invoke-Icacls $dataDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' `
        '*S-1-5-32-545:(OI)(CI)RX' /Q

    # Keep only what LinFan itself writes there - as real files and a real logs folder.
    foreach ($item in @(Get-ChildItem -LiteralPath $dataDir -Force)) {
        $expected = if ($item.PSIsContainer) { $item.Name -eq 'logs' }
                    else { $item.Name -eq 'config.json' -or $item.Name -like 'config.json.invalid*' -or
                           $item.Name -like 'lhm-restore.*.marker' }
        if ((Test-Link $item) -or -not $expected) { Remove-Entry $item }
    }
    $logDir = Join-Path $dataDir 'logs'
    if (Test-Path -LiteralPath $logDir) {
        foreach ($item in @(Get-ChildItem -LiteralPath $logDir -Force)) {
            # linfan.log* is the service's log, plausibility.log* the calibration check's trace (development builds).
            if ((Test-Link $item) -or $item.PSIsContainer -or
                ($item.Name -notlike 'linfan.log*' -and $item.Name -notlike 'plausibility.log*')) {
                Remove-Entry $item
            }
        }
    }

    # No links left, so the recursive passes stay inside the folder. /reset drops explicit entries
    # someone added to existing files; they inherit the folder's ACL from now on.
    Invoke-Icacls $dataDir /setowner '*S-1-5-32-544' /T /C /Q
    if (Get-ChildItem -LiteralPath $dataDir -Force) {
        Invoke-Icacls (Join-Path $dataDir '*') /reset /T /C /Q
    }
}
catch {
    Write-Warning ("The data folder '$dataDir' could not be locked down completely: $($_.Exception.Message)`n" +
        'Other local users may be able to plant files the service writes to.')
}

# --- Start the service ---
Write-Host '==> starting the service'
# Start-Service waits without a limit: a service stuck in START_PENDING would hang setup with no way to cancel it.
$service = Get-Service -Name $ServiceName
# Start() throws for a running service - one the SCM restarted after a crash in the meantime.
if ($service.Status -eq 'Stopped') {
    $service.Start()
}
try {
    $service.WaitForStatus('Running', '00:01:00')
}
catch {
    throw ("The LinFan service did not reach 'Running' within 60 seconds (state: " +
        "$((Get-Service -Name $ServiceName).Status)): $($_.Exception.Message)")
}
Get-Service -Name $ServiceName | Format-Table -AutoSize

# --- Up to 0.5 the daemon ran from its own Daemon\ folder with a second copy of the runtime. Removed only now that the
#     service runs from App\: a cancelled or failed install before this point leaves the old service runnable. Both
#     modes - the Inno installer leaves it to this script. A daemon started by hand from there keeps the folder (its
#     files would be deleted underneath it). 'rd' does not follow a junction, unlike Windows PowerShell 5.1's Remove-Item. ---
$oldDaemonDir = Join-Path $InstallDir 'Daemon'
if (Test-Path -LiteralPath $oldDaemonDir) {
    # The service already runs from App\ here; failing the install now would only undo that, so keep the folder instead.
    # Its PID is new since the start of the script.
    $serviceInfo = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'" -ErrorAction SilentlyContinue
    if ($serviceInfo) { $servicePid = [int]$serviceInfo.ProcessId }
    $keepReason = $null
    try {
        if (Get-HandStartedDaemon @('Daemon') $servicePid) { $keepReason = 'a LinFan daemon started by hand still runs from it' }
    }
    catch { $keepReason = "the running processes could not be checked ($($_.Exception.Message))" }
    if ($keepReason) {
        Write-Warning "'$oldDaemonDir' is no longer used but kept: $keepReason. Stop such a daemon, then delete the folder."
    }
    else {
        Write-Host "==> removing the old daemon folder $oldDaemonDir"
        & cmd.exe /c rd /s /q "`"$oldDaemonDir`"" | Out-Null
        if (Test-Path -LiteralPath $oldDaemonDir) {
            Write-Warning "'$oldDaemonDir' could not be removed completely - it is no longer used, delete it manually."
        }
    }
}

Write-Host ''
Write-Host 'Done.'
Write-Host "  GUI:     Start menu -> 'LinFan'  (start as a normal user, NOT as admin)"
Write-Host "  Service: Get-Service LinFan   |   Stop: Stop-Service LinFan"
Write-Host "  Config:  $env:ProgramData\linfan\config.json   (daemon is the sole writer)"
if ($guiWasRunning) {
    Write-Host ''
    Write-Host '  NOTE: the running GUI was closed for the upgrade - start it again from the Start menu.'
    Write-Host '        It is deliberately not restarted here: launched from this elevated shell it would'
    Write-Host '        inherit admin rights, and the GUI must stay unprivileged.'
}
if ($needRelogin) {
    Write-Host ''
    # Console output stays pure ASCII: Windows PowerShell reads a .ps1 without BOM as ANSI, so a
    # typographic dash would print as mojibake in the installer log.
    Write-Host "  NOTE: '$guiUser' was added to '$IpcGroup'. Windows only applies group membership at"
    Write-Host '        sign-in: LOG OUT AND BACK IN once, otherwise the GUI reports that access to the'
    Write-Host '        service is denied even though it is running.'
}
