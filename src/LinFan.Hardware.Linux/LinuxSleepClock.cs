// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace LinFan.Hardware.Linux;

/// <summary>
/// Notices that the system slept: <c>CLOCK_BOOTTIME</c> counts the time in suspend, <c>CLOCK_MONOTONIC</c> does not, so the
/// difference between the two grows by exactly the time slept. No D-Bus and no logind needed. Not thread-safe.
/// </summary>
internal sealed class LinuxSleepClock
{
    /// <summary>The clocks in nanoseconds, the boot clock read between the two monotonic ones.</summary>
    internal readonly record struct Reading(long MonotonicBefore, long Boot, long MonotonicAfter);

    /// <summary>Above any rounding, far below any sleep.</summary>
    private const long ThresholdNs = 1_000_000;

    private readonly Func<Reading?> _read;
    private long? _sleptAtMost; // the most the system can have slept until the last reading

    /// <param name="read">Test seam; <c>null</c>: the kernel's clocks. A reading of <c>null</c> is a clock that failed.</param>
    public LinuxSleepClock(Func<Reading?>? read = null)
    {
        _read = read ?? ReadClocks;
        Slept(); // the baseline: a sleep between opening the backend and the first question counts
    }

    /// <summary>
    /// Whether the system slept since the last call. The time slept so far lies between <c>boot - monotonic after</c> and
    /// <c>boot - monotonic before</c>, however long this thread was held up between the reads, so only a lower bound above the
    /// last upper bound proves a sleep. One that falls between two reads is reported now or by the next call. A failed
    /// reading says no and keeps the baseline.
    /// </summary>
    public bool Slept()
    {
        if (_read() is not { } now)
            return false;
        bool slept = _sleptAtMost is { } before && now.Boot - now.MonotonicAfter > before + ThresholdNs;
        _sleptAtMost = now.Boot - now.MonotonicBefore;
        return slept;
    }

    internal static Reading? ReadClocks() =>
        TryRead(ClockMonotonic, out long before) && TryRead(ClockBoottime, out long boot) && TryRead(ClockMonotonic, out long after)
            ? new Reading(before, boot, after)
            : null;

    private static bool TryRead(int clock, out long nanoseconds)
    {
        bool read = clock_gettime(clock, out Timespec time) == 0;
        nanoseconds = read ? time.Seconds * 1_000_000_000L + time.Nanoseconds : 0;
        return read;
    }

    // <linux/time.h>
    private const int ClockMonotonic = 1;
    private const int ClockBoottime = 7;

    /// <summary><c>struct timespec</c> as the <c>clock_gettime</c> symbol takes it: two C longs.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public nint Seconds;
        public nint Nanoseconds;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int clock_gettime(int clock, out Timespec time);
}
