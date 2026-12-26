// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Daemon;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// Deckt das aus <see cref="CalibrationCoordinator"/>/<see cref="IdentifyCoordinator"/> herausgezogene
/// Lauf-Gate ab: genau ein Lauf gleichzeitig, Kopplung ans Host-Token, Abbruch-und-Warten, sowie den Cooldown
/// nach einem Lauf (ablehnen oder melden, gegen Uhrensprünge gedeckelt).
/// </summary>
public class RunGateTests
{
    [Fact]
    public void TryBegin_WhenIdle_Succeeds_SecondCallWhileRunning_Fails()
    {
        var gate = new RunGate(CancellationToken.None);

        Assert.True(gate.TryBegin(out _));
        Assert.True(gate.IsRunning);
        Assert.False(gate.TryBegin(out _)); // läuft bereits - genau ein Lauf gleichzeitig

        gate.End();
        Assert.False(gate.IsRunning);
        Assert.True(gate.TryBegin(out _)); // Gate wieder frei
    }

    private sealed class Clock
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
    }

    [Fact]
    public void Cooldown_Ablehnen_OhneDasGateZuÖffnen_DanachFrei()
    {
        var clock = new Clock();
        var gate = new RunGate(CancellationToken.None, TimeSpan.FromSeconds(3), () => clock.Now);
        Assert.True(gate.TryBegin(out _, out TimeSpan first, refuseDuringCooldown: true));
        Assert.Equal(TimeSpan.Zero, first); // no run before: no cooldown
        gate.End();

        clock.Now += TimeSpan.FromSeconds(1);
        Assert.False(gate.TryBegin(out _, out TimeSpan left, refuseDuringCooldown: true));
        Assert.Equal(TimeSpan.FromSeconds(2), left);
        Assert.False(gate.IsRunning); // refused → no run begun

        clock.Now += TimeSpan.FromSeconds(2);
        Assert.True(gate.TryBegin(out _, out TimeSpan none, refuseDuringCooldown: true));
        Assert.Equal(TimeSpan.Zero, none);
    }

    [Fact]
    public void Cooldown_Melden_BeginntTrotzdem()
    {
        var clock = new Clock();
        var gate = new RunGate(CancellationToken.None, TimeSpan.FromSeconds(3), () => clock.Now);
        Assert.True(gate.TryBegin(out _));
        gate.End();

        clock.Now += TimeSpan.FromSeconds(1);
        Assert.True(gate.TryBegin(out _, out TimeSpan left));
        Assert.Equal(TimeSpan.FromSeconds(2), left);
        Assert.True(gate.IsRunning);

        // While a run goes on: refused, and no cooldown to report.
        Assert.False(gate.TryBegin(out _, out TimeSpan whileRunning));
        Assert.Equal(TimeSpan.Zero, whileRunning);
    }

    [Fact]
    public void Cooldown_NachUhrSprungZurück_HöchstensDerCooldown()
    {
        var clock = new Clock();
        var gate = new RunGate(CancellationToken.None, TimeSpan.FromSeconds(3), () => clock.Now);
        Assert.True(gate.TryBegin(out _));
        gate.End();

        clock.Now -= TimeSpan.FromHours(1); // NTP, suspend/resume
        Assert.True(gate.TryBegin(out _, out TimeSpan left));
        Assert.Equal(TimeSpan.FromSeconds(3), left);
    }

    [Fact]
    public void OhneCooldown_IstNieEtwasÜbrig()
    {
        var gate = new RunGate(CancellationToken.None);
        Assert.True(gate.TryBegin(out _));
        gate.End();

        Assert.True(gate.TryBegin(out _, out TimeSpan left, refuseDuringCooldown: true));
        Assert.Equal(TimeSpan.Zero, left);
    }

    [Fact]
    public void Cancel_WhenRunning_CancelsToken_ReturnsTrue_WhenIdleNotRun()
    {
        var gate = new RunGate(CancellationToken.None);
        Assert.True(gate.TryBegin(out CancellationToken token));

        bool idleRan = false;
        Assert.True(gate.Cancel(whenIdle: () => idleRan = true));
        Assert.False(idleRan);                    // ein Lauf war aktiv → whenIdle NICHT ausgeführt
        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public void Cancel_WhenIdle_RunsWhenIdle_ReturnsFalse()
    {
        var gate = new RunGate(CancellationToken.None);

        bool idleRan = false;
        Assert.False(gate.Cancel(whenIdle: () => idleRan = true));
        Assert.True(idleRan); // kein Lauf aktiv → whenIdle ausgeführt (z. B. Abschluss-Status quittieren)
    }

    [Fact]
    public void End_FreesGate()
    {
        var gate = new RunGate(CancellationToken.None);
        Assert.True(gate.TryBegin(out _));

        gate.End();

        Assert.False(gate.IsRunning);
        Assert.True(gate.TryBegin(out _)); // Gate freigegeben
    }

    [Fact]
    public async Task StopAsync_CancelsRun_AndAwaitsAttachedTask()
    {
        var gate = new RunGate(CancellationToken.None);
        Assert.True(gate.TryBegin(out CancellationToken token));

        // Ein Lauf, der bis zum Abbruch hängt und im finally - wie die Koordinatoren - das Gate schließt.
        Task run = Task.Run(async () =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { /* erwartet */ }
            finally { gate.End(); }
        });
        gate.Attach(run);
        Assert.True(gate.IsRunning);

        await gate.StopAsync(); // bricht ab UND wartet auf das Lauf-Ende

        Assert.True(run.IsCompleted);
        Assert.False(gate.IsRunning); // End() lief im finally des Laufs
    }

    [Fact]
    public void TryBegin_LinksRunTokenToHostToken()
    {
        using var host = new CancellationTokenSource();
        var gate = new RunGate(host.Token);

        Assert.True(gate.TryBegin(out CancellationToken token));
        Assert.False(token.IsCancellationRequested);

        host.Cancel();
        Assert.True(token.IsCancellationRequested); // Shutdown (Host-Token) bricht den Lauf ab
    }

    [Fact]
    public void TryPublish_OnlyWhileTheRunIsNotCanceled()
    {
        var gate = new RunGate(CancellationToken.None);
        int published = 0;
        Assert.False(gate.TryPublish(() => published++)); // no run

        gate.TryBegin(out _);
        Assert.True(gate.TryPublish(() => published++));
        gate.Cancel();
        Assert.False(gate.TryPublish(() => published++));

        Assert.Equal(1, published);
    }
}
