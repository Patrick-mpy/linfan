// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using LinFan.Daemon;
using LinFan.Ipc;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>How the Windows service tells that the daemon holding the endpoint is gone.</summary>
public class EndpointHolderWaitTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static EndpointHolderWait WaitWith(Func<EndpointHolder?> probe) =>
        new((_, _) => probe(), reprobeEvery: Fast, pollEvery: Fast);

    private static EndpointHolder Running(bool serving = true) => new(serving, Process.GetCurrentProcess());

    private static async Task<EndpointHolder> ExitedAsync()
    {
        // The SDK names its own host for child processes; output redirected only to keep the test log clean.
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var child = Process.Start(new ProcessStartInfo(dotnet, "--version")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync();
        return new EndpointHolder(serving: true, child);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime giveUp = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < giveUp, "condition not reached in time");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task AProbeThatFindsNothingWhileTheHolderRuns_KeepsWaiting_AndCountsItSilent()
    {
        // It timed out against a live daemon (or a stopped one whose only instance is taken): a fresh process would
        // regulate beside it. After a few such rounds it counts as silent - once.
        int probes = 0, silent = 0;
        var wait = WaitWith(() => Interlocked.Increment(ref probes) == 1 ? Running() : null);
        using var cts = new CancellationTokenSource();

        Task waiting = wait.UntilGoneAsync("linfan", null, false, () => Interlocked.Increment(ref silent), _ => { }, cts.Token);
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 10);

        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref silent));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task AFirstProbeThatFindsNothing_StillWaitsForTheProcessSeenHolding()
    {
        int probes = 0;
        var wait = WaitWith(() =>
        {
            Interlocked.Increment(ref probes);
            return null;
        });
        using var cts = new CancellationTokenSource();

        Task waiting = wait.UntilGoneAsync("linfan", Environment.ProcessId, false, () => { }, _ => { }, cts.Token);
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 5);

        Assert.False(waiting.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task WithoutAProcess_OnlyProbesInARowThatFindNothing_CountAsGone()
    {
        int probes = 0;
        var wait = WaitWith(() => Interlocked.Increment(ref probes) switch
        {
            1 or 3 => new EndpointHolder(serving: true, process: null),
            _ => null,
        });

        await wait.UntilGoneAsync("linfan", null, false, () => { }, _ => { }, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal(6, Volatile.Read(ref probes)); // 2 misses, an answer, then 3 misses in a row
    }

    [Fact]
    public async Task AProbeThatThrows_CountsAsFindingNothing()
    {
        // Rethrown, a failure that repeats would restart the service in a loop - the loop this wait replaces.
        int probes = 0, failures = 0;
        var wait = WaitWith(() =>
        {
            Interlocked.Increment(ref probes);
            throw new InvalidOperationException("probe broke");
        });

        await wait.UntilGoneAsync("linfan", null, false, () => { }, _ => Interlocked.Increment(ref failures),
            CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal(4, Volatile.Read(ref probes)); // the first, then three misses in a row without a process
        Assert.Equal(4, Volatile.Read(ref failures));
    }

    [Fact]
    public async Task AHolderThatHasExited_WithTheEndpointFree_IsGone()
    {
        EndpointHolder exited = await ExitedAsync();
        int probes = 0;
        var wait = WaitWith(() => Interlocked.Increment(ref probes) == 1 ? exited : null);

        await wait.UntilGoneAsync("linfan", null, false, () => { }, _ => { }, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal(2, Volatile.Read(ref probes));
    }

    [Fact]
    public async Task ADaemonThatTookTheEndpointMeanwhile_IsWaitedForInTurn()
    {
        EndpointHolder exited = await ExitedAsync();
        EndpointHolder exitedToo = await ExitedAsync();
        int probes = 0;
        var wait = WaitWith(() => Interlocked.Increment(ref probes) switch
        {
            1 => exited,
            2 => exitedToo, // another daemon, gone in turn
            _ => null,
        });

        await wait.UntilGoneAsync("linfan", null, false, () => { }, _ => { }, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal(3, Volatile.Read(ref probes));
    }

    [Fact]
    public async Task ASilentHolder_GetsOneHandOverPerEpisode()
    {
        // silent, silent, serving, silent: two episodes.
        int probes = 0, silent = 0;
        var wait = WaitWith(() => Interlocked.Increment(ref probes) switch
        {
            1 or 2 => Running(serving: false),
            3 => Running(serving: true),
            4 => Running(serving: false),
            _ => null,
        });
        using var cts = new CancellationTokenSource();

        Task waiting = wait.UntilGoneAsync("linfan", null, false, () => Interlocked.Increment(ref silent), _ => { }, cts.Token);
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 5);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        Assert.Equal(2, Volatile.Read(ref silent));
    }
}
