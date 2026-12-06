// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.App.Controllers;
using LinFan.App.Services;
using LinFan.Core.Models;
using LinFan.Core.Services;
using Xunit;

namespace LinFan.App.Tests;

/// <summary>
/// Waiting for the daemon's answer to an import or reset: its own answer settles it, a daemon that does not answer says
/// so at once, and without the connection or past the grace there is none.
/// </summary>
public sealed class ConfigAckWaiterTests
{
    private static MonitorSnapshot Connected(params ConfigResultReading[]? results) =>
        new("ok", [], [], AppConfig.Empty, Connected: true, ConfigResults: results);

    [Fact]
    public async Task ItsOwnAnswer_SettlesTheWait_AndIsHandedBack()
    {
        var waiter = new ConfigAckWaiter();
        Task<ConfigAck> ack = waiter.Arm("mine");

        ConfigResultReading? answer = waiter.Apply(Connected(
            new ConfigResultReading("other", ConfigChangeOutcome.OverLimits, 0),
            new ConfigResultReading("mine", ConfigChangeOutcome.Corrected, 2)), fresh: true);

        Assert.Equal("mine", answer?.RequestId);
        Assert.True(ack.IsCompleted);
        Assert.Equal(new ConfigAck(ConfigAckKind.Answered, ConfigChangeOutcome.Corrected, 2), await ack);
        Assert.Null(waiter.Apply(Connected(answer!), fresh: true)); // settled: a later snapshot hands back nothing
    }

    [Fact]
    public async Task ADaemonThatDoesNotAnswer_IsKnownAtOnce()
    {
        var waiter = new ConfigAckWaiter();
        Task<ConfigAck> ack = waiter.Arm("mine");

        waiter.Apply(Connected(null), fresh: false);

        Assert.True(ack.IsCompleted);
        Assert.Equal(ConfigAckKind.Unsupported, (await ack).Kind);
    }

    [Fact]
    public async Task AnotherGuisAnswer_OrNone_KeepsItWaiting_UntilTheGraceRunsOut()
    {
        var waiter = new ConfigAckWaiter();
        Task<ConfigAck> ack = waiter.Arm("mine");

        for (int i = 0; i < ConfigAckWaiter.GraceTicks - 1; i++)
            waiter.Apply(Connected(new ConfigResultReading("other", ConfigChangeOutcome.Applied, 0)), fresh: true);
        waiter.Apply(Connected(), fresh: false); // the last snapshot again: no new tick
        Assert.False(ack.IsCompleted);

        waiter.Apply(Connected(), fresh: true);
        Assert.True(ack.IsCompleted);
        Assert.Equal(ConfigAckKind.NoAnswer, (await ack).Kind);
    }

    [Fact]
    public async Task WithoutTheConnection_ANewerRequest_OrACancel_ThereIsNoAnswer()
    {
        var waiter = new ConfigAckWaiter();

        Task<ConfigAck> offline = waiter.Arm("a");
        waiter.Apply(MonitorSnapshot.Unavailable("weg", ConnectionProblem.Unreachable), fresh: true);
        Task<ConfigAck> superseded = waiter.Arm("b");
        Task<ConfigAck> newer = waiter.Arm("c");
        waiter.Cancel();

        Assert.True(offline.IsCompleted && superseded.IsCompleted && newer.IsCompleted);
        Assert.Equal(ConfigAckKind.NoAnswer, (await offline).Kind);
        Assert.Equal(ConfigAckKind.NoAnswer, (await superseded).Kind);
        Assert.Equal(ConfigAckKind.NoAnswer, (await newer).Kind);
    }
}
