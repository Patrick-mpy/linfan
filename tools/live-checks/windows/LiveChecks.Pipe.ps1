# SPDX-License-Identifier: GPL-3.0-or-later
# A minimal client of the daemon's IPC endpoint, \\.\pipe\linfan (src/LinFan.Ipc). Dot-sourced; functions only.
#
# Wire protocol, as the daemon speaks it:
#  - No handshake. The server starts sending snapshots (IpcSnapshot, camelCase JSON) once per tick right after the
#    connection is accepted (IpcServer.AcceptLoopAsync -> WriteSnapshotsAsync).
#  - NDJSON both ways: one UTF-8 JSON object per line, '\n' terminated (IpcJson.SerializeLine, NdjsonLineBuffer).
#  - Commands are IpcCommand: {"command":"...","target":"...","value":<int>}. "configOnChange" (what IpcClient sends on
#    connect) makes later snapshots carry the config only when it changed; the first one always carries it.
#  - A client that stops reading is dropped once 4 snapshots queue up (IpcServer.OutboxCapacity / WriteTimeout 5 s).
#    With no watching connection left the next tick ends every manual override (ControlLoopService.cs, HasWatchingClients),
#    so a hold lasts only while this client keeps reading: Read-PipeSnapshot is the caller's clock.
#  - The pipe must be owned by SYSTEM or the administrators (NamedPipeClientTransport.VerifyServerOwner).

function Open-LinFanPipe([int]$TimeoutMs = 3000) {
    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'linfan', [System.IO.Pipes.PipeDirection]::InOut,
        [System.IO.Pipes.PipeOptions]::Asynchronous, [System.Security.Principal.TokenImpersonationLevel]::Identification)
    try {
        $pipe.Connect($TimeoutMs)
        $owner = $pipe.GetAccessControl().GetOwner([System.Security.Principal.SecurityIdentifier]).Value
        if ($owner -notin @('S-1-5-18', 'S-1-5-32-544')) { throw "The pipe \\.\pipe\linfan is owned by $owner, not by SYSTEM or the administrators." }
    }
    catch { $pipe.Dispose(); throw }
    $conn = [pscustomobject]@{
        Pipe = $pipe; Buffer = (New-Object byte[] 65536); Pending = $null
        Partial = (New-Object System.IO.MemoryStream); Lines = (New-Object System.Collections.Queue); Config = $null
    }
    Send-PipeCommand $conn ([ordered]@{ command = 'configOnChange' })
    $conn
}

# The process at the other end of the pipe: the service, or a daemon someone started by hand.
function Get-PipeServerProcessId($Conn) {
    if (-not ('LinFanLiveChecks.PipeNative' -as [type])) {
        Add-Type -Namespace LinFanLiveChecks -Name PipeNative -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
public static extern bool GetNamedPipeServerProcessId(System.IntPtr pipe, out uint serverProcessId);
'@
    }
    [uint32]$id = 0
    if (-not [LinFanLiveChecks.PipeNative]::GetNamedPipeServerProcessId($Conn.Pipe.SafePipeHandle.DangerousGetHandle(), [ref]$id)) {
        throw "GetNamedPipeServerProcessId failed ($([Runtime.InteropServices.Marshal]::GetLastWin32Error()))."
    }
    [int]$id
}

function Send-PipeCommand($Conn, $Command) {
    # UTF8Encoding.GetBytes writes no BOM; a value must be a JSON integer (the server drops "217.0" without a word).
    $line = (ConvertTo-Json -InputObject $Command -Compress) + "`n"
    $bytes = [Text.Encoding]::UTF8.GetBytes($line)
    $Conn.Pipe.Write($bytes, 0, $bytes.Length)
    $Conn.Pipe.Flush()
}

function Close-LinFanPipe($Conn) {
    if ($Conn) { try { $Conn.Pipe.Dispose() } catch { } }
}

# The newest snapshot that arrived within $TimeoutMs (older ones queued meanwhile are skipped), or $null on timeout.
# Throws when the daemon closed the connection.
function Read-PipeSnapshot($Conn, [int]$TimeoutMs = 5000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ($Conn.Lines.Count -eq 0) {
        if ($null -eq $Conn.Pending) { $Conn.Pending = $Conn.Pipe.ReadAsync($Conn.Buffer, 0, $Conn.Buffer.Length) }
        $left = [int]($deadline - [DateTime]::UtcNow).TotalMilliseconds
        if ($left -le 0 -or -not $Conn.Pending.Wait($left)) { return $null }
        $n = $Conn.Pending.Result
        $Conn.Pending = $null
        if ($n -le 0) { throw 'The daemon closed the IPC connection.' }
        $start = 0
        while ($start -lt $n) {
            $nl = [Array]::IndexOf($Conn.Buffer, [byte]10, $start, $n - $start)
            if ($nl -lt 0) { $Conn.Partial.Write($Conn.Buffer, $start, $n - $start); break }
            $Conn.Partial.Write($Conn.Buffer, $start, $nl - $start)
            $Conn.Lines.Enqueue([Text.Encoding]::UTF8.GetString($Conn.Partial.ToArray()))
            $Conn.Partial.SetLength(0)
            $start = $nl + 1
        }
    }
    $latest = $null
    while ($Conn.Lines.Count -gt 0) {
        $text = $Conn.Lines.Dequeue()
        try { $snap = $text | ConvertFrom-Json } catch { continue }
        if ($snap.PSObject.Properties['config'] -and $null -ne $snap.config) { $Conn.Config = $snap.config }
        $latest = $snap
    }
    $latest
}

# IpcSnapshot.FailSafe is a FailSafeState name, "None" included; null from a daemon that predates it.
function Test-SnapshotFailSafe($Snapshot) { $Snapshot.failSafe -and $Snapshot.failSafe -ne 'None' }

function Get-SnapshotFan($Snapshot, [string]$FanId) { @($Snapshot.fans | Where-Object { $_.id -eq $FanId }) | Select-Object -First 1 }
