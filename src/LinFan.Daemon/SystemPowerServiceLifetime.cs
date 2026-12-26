// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;
using System.ServiceProcess;
using LinFan.Core.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LinFan.Daemon;

/// <summary>
/// The Windows service lifetime, telling the backend what only the service manager says. That a stop comes from Windows
/// powering off or restarting (SERVICE_CONTROL_SHUTDOWN) rather than from a Stop-Service: both end in the same
/// <c>StopApplication</c>, so only here can the two be told apart; the stop itself, and with it the hand-back, is
/// unchanged. And that Windows woke from sleep (SERVICE_CONTROL_POWEREVENT).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SystemPowerServiceLifetime : WindowsServiceLifetime
{
    private readonly ISystemPowerNotice _notice;
    private readonly ILogger _log;

    public SystemPowerServiceLifetime(
        ISystemPowerNotice notice,
        IHostEnvironment environment,
        IHostApplicationLifetime applicationLifetime,
        ILoggerFactory loggerFactory,
        IOptions<HostOptions> optionsAccessor,
        IOptions<WindowsServiceLifetimeOptions> windowsServiceOptionsAccessor)
        : base(environment, applicationLifetime, loggerFactory, optionsAccessor, windowsServiceOptionsAccessor)
    {
        _notice = notice;
        _log = loggerFactory.CreateLogger("LinFan.Lifetime");
        CanHandlePowerEvent = true; // before the service starts: the SCM is told once what it accepts
    }

    /// <summary>
    /// A wake-up goes to the backend, which the loop asks at its next pass. <c>ResumeAutomatic</c> comes after every sleep,
    /// <c>ResumeCritical</c> after one no notice preceded (old systems); <c>ResumeSuspend</c> only adds that a user is there.
    /// </summary>
    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        try
        {
            if (powerStatus is PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeCritical)
                _notice.SystemResumed();
        }
        catch
        {
            // Nothing here may reach the service manager's thread.
        }
        return base.OnPowerEvent(powerStatus);
    }

    /// <summary>The SCM's shutdown control; the notice goes out before the base class stops the host.</summary>
    protected override void OnShutdown()
    {
        try
        {
            _notice.SystemShuttingDown();
            // The only trace after the next boot that this path ran before the hand-back.
            _log.LogInformation("Windows is shutting down: no full-speed write before a firmware hand-back.");
        }
        catch
        {
            // Nothing here may keep the base class from stopping the host: that stop is the hand-back.
        }
        finally
        {
            base.OnShutdown();
        }
    }
}
