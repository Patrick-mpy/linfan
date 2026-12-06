// SPDX-License-Identifier: GPL-3.0-or-later

using LinFan.Core.Abstractions;
using LinFan.Core.Models;
using LinFan.Core.Services;
using LinFan.Daemon;
using LinFan.Ipc.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LinFan.Daemon.Tests;

/// <summary>
/// The calibration check end to end in the daemon: a fan that stands where its calibration says it turns (unplugged) is
/// reported in the snapshot and traced, while the user holds it at its start point and moves it around above it.
/// </summary>
public partial class ControlLoopServiceTests
{
    private const string StallFan = "hwmon7/pwm1";

    /// <summary>The Test-Box fan's series: stands up to 72, starts from standstill at 88.</summary>
    private static FakeConfigStore StartsAt88Store() => new()
    {
        Exists = true,
        Stored = AppConfig.Empty with
        {
            OnboardingCompleted = true,
            PlausibilityTrace = true,
            Fans =
            [
                new FanConfig
                {
                    FanId = StallFan,
                    Calibration = new FanCalibration
                    {
                        StartPwm = 88,
                        MinRpm = 398,
                        MaxRpm = 1014,
                        Tachometer = "hwmon7/fan1",
                        Samples =
                        [
                            new(0, 0), new(32, 0), new(64, 0), new(72, 0), new(80, 398), new(96, 489), new(128, 623),
                            new(160, 731), new(192, 842), new(224, 957), new(255, 1014),
                        ],
                    },
                },
            ],
        },
    };

    /// <summary>
    /// A fan side that reads every PWM between the ends back one step low, like LibreHardwareMonitor, which keeps a
    /// percentage (88 → 34.5 % → 87).
    /// </summary>
    private sealed class OneStepLowReadBack(FakeHardware inner) : IFanController
    {
        public IReadOnlyList<FanDescriptor> DiscoverFans() => inner.DiscoverFans();
        public bool CanControl(FanId id) => inner.CanControl(id);
        public FanMode GetMode(FanId id) => inner.GetMode(id);
        public void SetMode(FanId id, FanMode mode) => inner.SetMode(id, mode);
        public byte GetPwm(FanId id)
        {
            byte pwm = inner.GetPwm(id);
            return pwm is > 0 and < 255 ? (byte)(pwm - 1) : pwm;
        }

        public void SetPwm(FanId id, byte value) => inner.SetPwm(id, value);
        public void RestoreDefaults() => inner.RestoreDefaults();
        public void Dispose() => inner.Dispose();
    }

    [Theory]
    [InlineData(false, 88)]
    [InlineData(true, 87)]   // the start point read back one step low is still the start point
    public async Task AnUnpluggedFan_HeldAtItsStartPointAndMovedAboveIt_IsReportedAsStalling_AndTraced(
        bool readBackLow, int startPointReadBack)
    {
        string dir = Path.Combine(Path.GetTempPath(), "linfan-trace-" + Guid.NewGuid().ToString("N"));
        string trace = Path.Combine(dir, PlausibilityTraceWriter.FileName);
        try
        {
            var hw = FanRig();
            hw.RpmForPwm = _ => 0;                                   // unplugged: the tach reads 0 at every PWM
            var ipc = new FakeIpcServer();
            // One second per check: the minute is counted in checks, not in test time.
            var check = new CalibrationPlausibility(TimeSpan.FromSeconds(1), time: new SteppingClock(TimeSpan.FromSeconds(1)));
            IFanController fans = readBackLow ? new OneStepLowReadBack(hw) : hw;
            var service = new ControlLoopService(hw, fans, StartsAt88Store(), ipc, NullLogger<ControlLoopService>.Instance,
                FastTick, dryRunOverride: false, calibrationPlausibility: check, plausibilityTracePath: trace);
            using var cts = new CancellationTokenSource();
            await StartAndWaitReadyAsync(service, ipc, cts.Token);

            ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: StallFan, Value: 88));
            await WaitUntilAsync(() =>
                LastStallFan(ipc) is { ControlState: nameof(FanControlState.Manual) } f && f.Pwm == startPointReadBack);
            int[] moves = [105, 222, 235, 88, 94, 173];             // by hand, never below the start point
            await PassChecksAsync(ipc, 20);                          // past the settle time at the start point
            foreach (int pwm in moves)
            {
                ipc.Emit(new IpcCommand(IpcCommand.SetManualPwm, Target: StallFan, Value: pwm));
                await PassChecksAsync(ipc, 3);
            }
            await WaitUntilAsync(() => LastStallFan(ipc)?.CalibrationMismatch == "Stalls", timeoutMs: 10_000);
            await service.StopAsync(cts.Token);

            List<IpcFan> judged = ipc.Broadcasts.Select(CheckedFan)
                .SkipWhile(f => f.ControlState != nameof(FanControlState.Manual))
                .ToList();
            int reported = judged.FindIndex(f => f.CalibrationMismatch == "Stalls");
            // Settled after 10 s, standing for 60 s more: the 71st reading - across every PWM change.
            Assert.Equal(70, reported);
            Assert.All(judged.Take(reported + 1), f =>
            {
                Assert.Equal(nameof(FanControlState.Manual), f.ControlState);
                Assert.Equal(0.0, f.Rpm);
                Assert.InRange(f.Pwm, startPointReadBack, 255);
            });
            Assert.Equal(startPointReadBack, judged[0].Pwm);
            Assert.All(moves.Where(m => m != 88), m =>
                Assert.Contains(judged.Take(reported), f => f.Pwm == (readBackLow ? m - 1 : m)));
            Assert.All(judged.Skip(reported), f => Assert.Equal("Stalls", f.CalibrationMismatch)); // it stays

            // A line when the verdict changes: standing at the start point once settled, then reported.
            string[] lines = File.ReadAllLines(trace)
                .Where(l => l.Contains($"fan={StallFan} ", StringComparison.Ordinal))
                .ToArray();
            Assert.Collection(lines,
                l => Assert.Contains($"pwm={startPointReadBack} rpm=0 ", l, StringComparison.Ordinal),
                l => Assert.Contains("verdict=Stalls reported=Stalls", l, StringComparison.Ordinal));
            Assert.Contains("verdict=Stalls reported=-", lines[0], StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    private static IpcFan? LastStallFan(FakeIpcServer ipc) => LastSnapshot(ipc)?.Fans.SingleOrDefault(f => f.Id == StallFan);

    /// <summary>Waits for <paramref name="count"/> more snapshots: ticks, each with one calibration check.</summary>
    private static async Task PassChecksAsync(FakeIpcServer ipc, int count)
    {
        int target = ipc.Broadcasts.Count + count;
        await WaitUntilAsync(() => ipc.Broadcasts.Count >= target, timeoutMs: 10_000);
    }
}
