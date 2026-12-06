// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using System.Diagnostics;

namespace LinFan.Ipc;

/// <summary>
/// A daemon found holding the IPC endpoint by a probe: whether it serves, and - where the transport can name it (the
/// Windows pipe) - its process, opened while the probe's connection still stood, so the id cannot have been reused.
/// </summary>
public sealed class EndpointHolder : IDisposable
{
    private readonly Process? _process;
    private volatile bool _waitFailed;

    /// <param name="serving">See <see cref="Serving"/>.</param>
    /// <param name="process">The holding process, if known; this holder owns it and disposes it.</param>
    internal EndpointHolder(bool serving, Process? process)
    {
        Serving = serving;
        _process = process;
    }

    /// <summary>
    /// A holder seen earlier and known only by its process id - when a later probe finds nothing. Unlike a probe's, the
    /// process is looked up afterwards: should the id have been reused meanwhile, a wait on it only lasts longer.
    /// </summary>
    public static EndpointHolder Seen(bool serving, int? processId)
    {
        Process? process = null;
        if (processId is { } pid)
        {
            try
            {
                process = Process.GetProcessById(pid);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // gone already, or not to be opened: a holder without a process
            }
        }
        return new EndpointHolder(serving, process);
    }

    /// <summary>It sent its snapshot (or closed the probe at its client cap); otherwise it holds the endpoint silently.</summary>
    public bool Serving { get; }

    /// <summary>The holding process's id, if known.</summary>
    public int? ProcessId => _process?.Id;

    /// <summary>Whether there is a process to wait on - no longer once waiting on it failed.</summary>
    public bool HasProcess => _process is not null && !_waitFailed;

    /// <summary>
    /// Completes once the holding process has exited; never, if there is no process to wait on - including when the wait
    /// itself fails, so a caller never spins on a wait that ends at once.
    /// </summary>
    public async Task WaitForExitAsync(CancellationToken ct)
    {
        if (HasProcess)
        {
            try
            {
                await _process!.WaitForExitAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                _waitFailed = true;
            }
        }
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
    }

    /// <summary>Whether the holding process has exited (<c>false</c> without one, or when that cannot be read).</summary>
    public bool HasExited
    {
        get
        {
            try
            {
                return HasProcess && _process!.HasExited;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                return false;
            }
        }
    }

    public void Dispose() => _process?.Dispose();
}
