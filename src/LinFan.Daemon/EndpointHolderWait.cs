// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Ipc;
using LinFan.Ipc.Transport;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace LinFan.Daemon;

/// <summary>
/// How the Windows service waits while another daemon - one started by hand - holds the IPC endpoint, instead of ending
/// with exit 3 and being restarted by the service manager every few seconds. Once that daemon is gone the service ends
/// with <see cref="DaemonHost.RestartToTakeOverExitCode"/>, so its failure actions start a fresh process: one whose
/// hardware library opens after the other process closed its own, and that judges the crash markers only then.
/// Only the service waits; a daemon started by hand, and every daemon on Linux, keeps exit 3.
/// </summary>
internal sealed class EndpointHolderWait
{
    /// <summary>How often a holder whose process is known is probed again - a daemon that stops sending later is found.</summary>
    private static readonly TimeSpan DefaultReprobeEvery = TimeSpan.FromSeconds(30);

    /// <summary>How often a holder without a process to wait on is probed.</summary>
    private static readonly TimeSpan DefaultPollEvery = TimeSpan.FromSeconds(5);

    private readonly Func<string, CancellationToken, EndpointHolder?> _probe;
    private readonly TimeSpan _reprobeEvery;
    private readonly TimeSpan _pollEvery;

    /// <param name="probe">The daemon holding the endpoint now, owner checked; <c>null</c> if none (free, squatter, no answer).</param>
    /// <param name="reprobeEvery">Test seam, see <see cref="DefaultReprobeEvery"/>.</param>
    /// <param name="pollEvery">Test seam, see <see cref="DefaultPollEvery"/>.</param>
    internal EndpointHolderWait(
        Func<string, CancellationToken, EndpointHolder?> probe, TimeSpan? reprobeEvery = null, TimeSpan? pollEvery = null)
    {
        _probe = probe;
        _reprobeEvery = reprobeEvery ?? DefaultReprobeEvery;
        _pollEvery = pollEvery ?? DefaultPollEvery;
    }

    /// <summary>The wait for this process: only under the Windows service manager, <c>null</c> otherwise.</summary>
    public static EndpointHolderWait? ForThisProcess() =>
        WindowsServiceHelpers.IsWindowsService() ? new EndpointHolderWait(IpcTransportFactory.ProbeEndpointHolder) : null;

    /// <summary>
    /// Completes once no daemon holds <paramref name="endpoint"/> any more: the holding process has exited and the
    /// endpoint is free - or held by a squatter, which the fresh process tells apart and does not wait for. A daemon
    /// that took the endpoint meanwhile is waited for in turn. A holder that sends nothing gets
    /// <paramref name="onSilent"/> once per episode (until it serves again); <paramref name="silentHandled"/>: that was
    /// already done for the current one.
    /// <para>
    /// Gone takes positive proof. A probe that finds nothing while the holder's process still runs (it timed out, or a
    /// stopped daemon's only instance is taken) means keep waiting - the fresh process would regulate beside that
    /// daemon - and after <see cref="MissesUntilSilent"/> such rounds the holder counts as silent. Without a process to
    /// wait on, only <see cref="MissesUntilGone"/> probes in a row that find nothing count as gone. The first probe is no
    /// exception: if it finds nothing, the process <paramref name="holderProcessId"/> named when the holder was seen is
    /// the reference - should that id have been reused meanwhile, the wait only lasts longer. A probe that throws counts
    /// as one that found nothing (<paramref name="onProbeFailed"/> hears of it): a failure that repeats must not turn the
    /// service into the restart loop this wait replaces.
    /// </para>
    /// </summary>
    public async Task UntilGoneAsync(string endpoint, int? holderProcessId, bool silentHandled, Action onSilent,
        Action<Exception> onProbeFailed, CancellationToken ct)
    {
        EndpointHolder? current = await ProbeAsync(endpoint, onProbeFailed, ct).ConfigureAwait(false)
            ?? EndpointHolder.Seen(serving: !silentHandled, holderProcessId);
        try
        {
            silentHandled = Observe(current, silentHandled, onSilent);
            int misses = 0;
            while (current is not null)
            {
                bool exited = await WaitRoundAsync(current, ct).ConfigureAwait(false);
                EndpointHolder? next = await ProbeAsync(endpoint, onProbeFailed, ct).ConfigureAwait(false);
                if (next is null && !exited)
                {
                    misses++;
                    if (current.HasProcess)
                    {
                        if (misses >= MissesUntilSilent && !silentHandled)
                        {
                            onSilent();
                            silentHandled = true;
                        }
                        continue;
                    }
                    if (misses < MissesUntilGone)
                        continue;
                }

                misses = 0;
                current.Dispose();
                current = next;
                if (current is not null)
                    silentHandled = Observe(current, silentHandled, onSilent);
            }
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>Probe rounds without an answer, the holder's process still running, after which it counts as silent.</summary>
    private const int MissesUntilSilent = 3;

    /// <summary>Probe rounds in a row without an answer after which a holder with no process to wait on counts as gone.</summary>
    private const int MissesUntilGone = 3;

    /// <summary>A serving holder ends the silent episode; a silent one starts it (once). Returns the new silentHandled.</summary>
    private static bool Observe(EndpointHolder holder, bool silentHandled, Action onSilent)
    {
        if (holder.Serving)
            return false;
        if (!silentHandled)
            onSilent();
        return true;
    }

    /// <summary>Waits for the holder's process to exit or the next probe to be due; whether it exited.</summary>
    private async Task<bool> WaitRoundAsync(EndpointHolder holder, CancellationToken ct)
    {
        using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task exit = holder.WaitForExitAsync(round.Token);
        await Task.WhenAny(exit, Task.Delay(holder.HasProcess ? _reprobeEvery : _pollEvery, round.Token))
            .ConfigureAwait(false);
        round.Cancel();
        ct.ThrowIfCancellationRequested();
        return exit.IsCompletedSuccessfully || holder.HasExited;
    }

    // The probe blocks (connect, then up to 10 s for a snapshot): off the caller's thread.
    private async Task<EndpointHolder?> ProbeAsync(string endpoint, Action<Exception> onProbeFailed, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => _probe(endpoint, ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            onProbeFailed(ex);
            return null;
        }
    }
}
