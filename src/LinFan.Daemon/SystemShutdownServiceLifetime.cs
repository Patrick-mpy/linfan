// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Versioning;
using LinFan.Core.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LinFan.Daemon;

/// <summary>
/// The Windows service lifetime, telling the backend when the stop comes from Windows powering off or restarting
/// (SERVICE_CONTROL_SHUTDOWN) rather than from a Stop-Service: both end in the same <c>StopApplication</c>, so only here
/// can the two be told apart. The stop itself, and with it the hand-back, is unchanged.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SystemShutdownServiceLifetime : WindowsServiceLifetime
{
    private readonly ISystemShutdownNotice _notice;
    private readonly ILogger _log;

    public SystemShutdownServiceLifetime(
        ISystemShutdownNotice notice,
        IHostEnvironment environment,
        IHostApplicationLifetime applicationLifetime,
        ILoggerFactory loggerFactory,
        IOptions<HostOptions> optionsAccessor,
        IOptions<WindowsServiceLifetimeOptions> windowsServiceOptionsAccessor)
        : base(environment, applicationLifetime, loggerFactory, optionsAccessor, windowsServiceOptionsAccessor)
    {
        _notice = notice;
        _log = loggerFactory.CreateLogger("LinFan.Lifetime");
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
