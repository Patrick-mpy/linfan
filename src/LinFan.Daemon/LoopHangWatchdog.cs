// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LinFan.Core.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinFan.Daemon;

/// <summary>
/// The Windows service's counterpart to systemd's <c>WatchdogSec=</c>: when the control loop stops beating for
/// <see cref="DefaultThreshold"/>, the fans go back to the safe state and the process ends hard, so the service manager
/// counts a crash and starts a fresh one (failure actions, <c>Install-LinFan.ps1</c>). Without it a hung loop leaves a
/// silent-stopped fan standing and runs no over-temperature watchdog. Only for the Windows service (see
/// <see cref="DaemonHost.ConfigureServices"/>): Linux has the unit's watchdog, and a daemon started by hand has someone
/// watching it.
/// <para>
/// Time is counted only while the watchdog itself keeps running: a gap of its own above <see cref="MaxGap"/> - sleep,
/// hibernation (the service resumes with the same process), a paused VM, a debugger - starts the count over instead of
/// counting as a hang.
/// </para>
/// </summary>
internal sealed class LoopHangWatchdog : ILoopHeartbeat
{
    /// <summary>
    /// How long the loop may go without a beat. At least six of the longest poll intervals
    /// (<see cref="LinFan.Core.Services.ConfigSanitizer.MaxPollIntervalMs"/>), so only a hang reaches it.
    /// </summary>
    internal static readonly TimeSpan DefaultThreshold = TimeSpan.FromSeconds(30);

    /// <summary>A gap of the watchdog's own above this is a pause of the machine or the process, never a hang.</summary>
    internal static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan DefaultWakeInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long the restore may take before the process ends anyway.</summary>
    private static readonly TimeSpan DefaultReleaseBudget = TimeSpan.FromSeconds(5);

    /// <summary>How long the log lines together may hold up the end of the process once the restore is done or given up.</summary>
    internal static readonly TimeSpan LogBudget = TimeSpan.FromMilliseconds(200);

    private const int Idle = 0, Armed = 1, Disarmed = 2, Tripped = 3;

    private readonly IFanController _fans;
    private readonly ILogger _log;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, bool> _wait;
    private readonly Action _terminate;
    private readonly TimeSpan _threshold;
    private readonly TimeSpan _wakeInterval;
    private readonly TimeSpan _releaseBudget;
    private readonly ManualResetEventSlim _disarmed = new();

    private int _state = Idle;
    private long _beats;

    // Written by the release thread, read only once that has ended.
    private Exception? _restoreFailure;

    // The watchdog thread's own (or a test's that drives Check without one).
    private long _seenBeats;
    private TimeSpan _overdue;

    /// <param name="fans">The daemon's wrapped controller (synchronizer over pump guard), so pumps stay at full speed.</param>
    /// <param name="terminate">Ends the process; returns only in tests.</param>
    /// <param name="clock">Test seam: the watchdog's own time.</param>
    /// <param name="wait">Test seam: waits up to the given time, <c>true</c> once disarmed (default: the disarm event).</param>
    /// <param name="threshold">Test seam, see <see cref="DefaultThreshold"/>.</param>
    /// <param name="wakeInterval">Test seam: how often the watchdog looks.</param>
    /// <param name="releaseBudget">Test seam, see <see cref="DefaultReleaseBudget"/>.</param>
    internal LoopHangWatchdog(
        IFanController fans, ILogger? log, Action terminate, TimeProvider? clock = null, Func<TimeSpan, bool>? wait = null,
        TimeSpan? threshold = null, TimeSpan? wakeInterval = null, TimeSpan? releaseBudget = null)
    {
        _fans = fans;
        _log = log ?? NullLogger.Instance;
        _terminate = terminate;
        _clock = clock ?? TimeProvider.System;
        _wait = wait ?? _disarmed.Wait;
        _threshold = threshold ?? DefaultThreshold;
        _wakeInterval = wakeInterval ?? DefaultWakeInterval;
        _releaseBudget = releaseBudget ?? DefaultReleaseBudget;
    }

    /// <summary>The watchdog that really ends this process - only for the Windows service.</summary>
    [SupportedOSPlatform("windows")]
    internal static LoopHangWatchdog ForWindowsService(IFanController fans, ILogger? log)
    {
        // Bound now, not on the way out: nothing on the firing path should have to load anything.
        IntPtr self = GetCurrentProcess();
        Marshal.Prelink(typeof(LoopHangWatchdog).GetMethod(nameof(TerminateProcess), BindingFlags.NonPublic | BindingFlags.Static)!);
        return new LoopHangWatchdog(fans, log, () => TerminateThisProcess(self));
    }

    public void Beat()
    {
        Interlocked.Increment(ref _beats);
        if (Volatile.Read(ref _state) == Idle && Interlocked.CompareExchange(ref _state, Armed, Idle) == Idle)
        {
            // Not the thread pool: a starved pool must not starve the watchdog of the loop it watches.
            new Thread(Watch) { IsBackground = true, Name = "LinFan loop watchdog" }.Start();
        }
    }

    public void Disarm()
    {
        // From Idle too: a beat that comes after a stop must not arm it.
        int state = Volatile.Read(ref _state);
        while (state is Idle or Armed)
        {
            int seen = Interlocked.CompareExchange(ref _state, Disarmed, state);
            if (seen == state)
                break;
            state = seen;
        }
        _disarmed.Set();
    }

    private void Watch()
    {
        long last = _clock.GetTimestamp();
        while (!_wait(_wakeInterval))
        {
            long now = _clock.GetTimestamp();
            TimeSpan gap = _clock.GetElapsedTime(last, now);
            last = now;
            if (Check(gap))
            {
                Fire();
                return;
            }
        }
    }

    /// <summary>
    /// One look, <paramref name="gap"/> after the last one: whether the loop has now gone <see cref="DefaultThreshold"/>
    /// without a beat. Only ever called by one thread at a time.
    /// </summary>
    internal bool Check(TimeSpan gap)
    {
        if (Volatile.Read(ref _state) != Armed)
            return false;
        long beats = Interlocked.Read(ref _beats);
        if (gap > MaxGap || beats != _seenBeats)
        {
            _seenBeats = beats;
            _overdue = TimeSpan.Zero;
            return false;
        }
        _overdue += gap;
        return _overdue >= _threshold;
    }

    /// <summary>
    /// Safe state, then the end of the process - whatever happens in between. A <see cref="Disarm"/> that got there
    /// first wins: then nothing is done.
    /// </summary>
    internal void Fire()
    {
        if (Interlocked.CompareExchange(ref _state, Tripped, Armed) != Armed)
            return;
        var lines = new List<Thread>(2);
        try
        {
            // The hung loop may wake up any moment: from here on no manual write may undo the restore.
            (_fans as IManualWriteLatch)?.BlockManualWrites();
            // Each line on a thread of its own, the first before the restore: a sink that blocks must hold up neither the
            // restore nor the end, and a restore that hangs must not cost the line.
            StartLine(lines, () => _log.LogCritical(
                "The control loop has not run for {Seconds:0} s - restoring the fans, then ending the process.",
                _threshold.TotalSeconds));
            // Its own thread: the backend's restore can wait on a lock the hung loop holds (an LHM update in progress).
            var release = new Thread(Release) { IsBackground = true, Name = "LinFan loop watchdog restore" };
            release.Start();
            if (!release.Join(_releaseBudget))
            {
                StartLine(lines, () => _log.LogCritical(
                    "The restore did not finish within {Seconds:0} s - ending the process anyway.",
                    _releaseBudget.TotalSeconds));
            }
            else if (_restoreFailure is { } failure)
            {
                StartLine(lines, () => _log.LogError(failure,
                    "The restore failed - the hardware was released all the same, the process ends."));
            }
            // A moment for the lines to reach the log, never more than that.
            long start = Stopwatch.GetTimestamp();
            foreach (Thread line in lines)
            {
                TimeSpan left = LogBudget - Stopwatch.GetElapsedTime(start);
                if (left <= TimeSpan.Zero || !line.Join(left))
                    break;
            }
        }
        catch (Exception)
        {
            // nothing may keep the process from ending
        }
        finally
        {
            _terminate();
        }
    }

    private static void StartLine(List<Thread> lines, Action log)
    {
        try
        {
            var line = new Thread(() =>
            {
                try { log(); }
                catch (Exception) { /* a line that fails is lost, nothing else */ }
            })
            { IsBackground = true, Name = "LinFan loop watchdog log" };
            line.Start();
            lines.Add(line);
        }
        catch (Exception)
        {
            // no thread, no line: it must never cost the restore
        }
    }

    private void Release()
    {
        try
        {
            try { _fans.RestoreDefaults(); }
            catch (Exception ex) { _restoreFailure = ex; }
            // Hands the hardware back - the backend restores again and keeps its crash marker unless that was clean, so
            // the fresh process starting in 3 s judges the fans correctly.
            _fans.Dispose();
        }
        catch (Exception)
        {
            // an exception escaping this thread would end the process its own way, outside the budget
        }
    }

    [SupportedOSPlatform("windows")]
    private static void TerminateThisProcess(IntPtr self)
    {
        // Not Environment.Exit: its ProcessExit handlers (the host's, the loggers') may wait on what hangs.
        TerminateProcess(self, DaemonHost.LoopHangExitCode);
        // TerminateProcess on this process's own handle does not fail; should it all the same, FailFast also skips every
        // handler (it may take a moment to write the error report).
        Environment.FailFast("LinFan: the control loop hangs and the process could not be terminated.");
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}
