// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace LinFan.App.Services;

/// <summary>
/// Windows „Install update“: downloads the setup into a new folder under the user's temp folder, checks size and SHA256
/// against the release, the signature against <see cref="UpdateTrust"/> and its version resource against the release
/// (<see cref="IsLinFanSetup"/>), and runs it with <see cref="SetupArguments"/>.
/// <para>
/// The setup is started like a double-click, not with the <c>runas</c> verb: it raises the one UAC prompt itself and
/// keeps an unelevated process of the user, which is what lets its <c>/RELAUNCH</c> entry start the new GUI without admin
/// rights (<c>runasoriginaluser</c> in <c>packaging/windows/linfan.iss</c>). The GUI stays open meanwhile: if the setup
/// proceeds, it closes the GUI through the Restart Manager before replacing the files; if the UAC prompt is declined or
/// setup stops early, it just ends and the GUI says so.
/// </para>
/// </summary>
public sealed class UpdateInstaller : IUpdateInstaller
{
    /// <summary>
    /// Silent with a progress window. No <c>/SUPPRESSMSGBOXES</c>: someone is at the screen, and setup's error boxes
    /// (the service could not be stopped or set up again) are the only report of a failed update.
    /// </summary>
    internal const string SetupArguments = "/SP- /SILENT /NORESTART /CLOSEAPPLICATIONS /RELAUNCH";

    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\LinFan_is1";

    /// <summary>A download that receives nothing for this long has stalled.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly Func<string, PublisherSignature> _signature;
    private readonly Func<string, string, bool> _isRelease;
    private readonly Func<string, Task<bool>> _runSetup;
    private readonly string _downloadRoot;
    private readonly Lazy<bool> _supported;
    private readonly Lazy<PublisherSignature> _thisBuild;

    /// <param name="http">Download client; tests inject a stub.</param>
    /// <param name="signature">Signature check of a file; standard is Authenticode (Windows).</param>
    /// <param name="isRelease">Is the file LinFan's setup of this version? Standard <see cref="IsLinFanSetup"/>.</param>
    /// <param name="runSetup">Starts the setup and waits for its end; <c>false</c> if it did not start.</param>
    /// <param name="downloadRoot">Parent of the download folders; standard <c>%TEMP%\LinFan-Update</c>.</param>
    /// <param name="thisBuild">Path of the running executable, whose signature decides whether unsigned setups may run.</param>
    public UpdateInstaller(
        HttpClient? http = null, Func<string, PublisherSignature>? signature = null,
        Func<string, string, bool>? isRelease = null, Func<string, Task<bool>>? runSetup = null,
        string? downloadRoot = null, string? thisBuild = null)
    {
        // The whole download may take minutes on a slow line; a stall is caught per read (StallTimeout) instead.
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("LinFan-Update");
        _signature = signature ?? DefaultSignature;
        _isRelease = isRelease ?? IsLinFanSetup;
        _runSetup = runSetup ?? DefaultRunSetup;
        _downloadRoot = downloadRoot ?? Path.Combine(Path.GetTempPath(), "LinFan-Update");
        _supported = new Lazy<bool>(InstalledBySetup);
        string? self = thisBuild ?? Environment.ProcessPath;
        // An unknown own path counts as signed: the stricter rule then applies.
        _thisBuild = new Lazy<PublisherSignature>(() => self is null ? PublisherSignature.SignPath : _signature(self));
    }

    public bool IsSupported => _supported.Value;

    public async Task<UpdateInstallOutcome> InstallAsync(
        UpdateSetupAsset setup, Action<UpdateInstallProgress> progress, CancellationToken ct)
    {
        string dir;
        try
        {
            // Off the caller's (UI) thread: clearing an earlier download may hold a whole setup, and a virus scanner can
            // stall file calls for seconds.
            dir = await Task.Run(NewDownloadFolder, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return UpdateInstallOutcome.DownloadFailed;
        }
        string path = Path.Combine(dir, setup.Name);
        try
        {
            try
            {
                await DownloadAsync(setup, path, progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return UpdateInstallOutcome.Cancelled;
            }
            catch (InvalidDataException)
            {
                return UpdateInstallOutcome.Corrupt;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                           or OperationCanceledException)
            {
                return UpdateInstallOutcome.DownloadFailed;
            }

            progress(new UpdateInstallProgress(UpdateInstallStep.Verifying, 100));
            // Reopened read-only and shared for reading only, and held until the setup ends or closes the GUI: what is
            // hashed and checked here is what runs - nothing can rewrite or replace the file in between.
            await using FileStream held = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (held.Length != setup.Size
                || !(await SHA256.HashDataAsync(held, CancellationToken.None).ConfigureAwait(false)).AsSpan()
                    .SequenceEqual(setup.Sha256))
                return UpdateInstallOutcome.Corrupt;
            if (!UpdateTrust.MayRun(_thisBuild.Value, _signature(path)) || !_isRelease(path, setup.Version))
                return UpdateInstallOutcome.Untrusted;

            progress(new UpdateInstallProgress(UpdateInstallStep.SetupRunning, 100));
            return await _runSetup(path).ConfigureAwait(false)
                ? UpdateInstallOutcome.SetupEnded
                : UpdateInstallOutcome.NotStarted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return UpdateInstallOutcome.DownloadFailed; // the finished download could not be reopened
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private async Task DownloadAsync(
        UpdateSetupAsset setup, string path, Action<UpdateInstallProgress> progress, CancellationToken ct)
    {
        progress(new UpdateInstallProgress(UpdateInstallStep.Downloading, 0));
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        using HttpResponseMessage resp = await _http
            .GetAsync(setup.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        if (resp.Content.Headers.ContentLength is long announced && announced != setup.Size)
            throw new InvalidDataException("The download's length differs from the release's asset size.");

        await using Stream source = await resp.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        await using FileStream target = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        byte[] buffer = new byte[81920];
        long total = 0;
        int lastPercent = 0;
        while (true)
        {
            stall.CancelAfter(StallTimeout);
            int read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
            if (total > setup.Size)
                throw new InvalidDataException("The download is larger than the release's asset size.");
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            int percent = (int)(total * 100 / setup.Size);
            if (percent != lastPercent)
            {
                lastPercent = percent;
                progress(new UpdateInstallProgress(UpdateInstallStep.Downloading, percent));
            }
        }
    }

    /// <summary>A new, empty folder for this download; earlier ones (left when the setup closed the GUI) go first.</summary>
    private string NewDownloadFolder()
    {
        if (Directory.Exists(_downloadRoot))
            foreach (string old in Directory.EnumerateDirectories(_downloadRoot))
                TryDelete(old);
        string dir = Path.Combine(_downloadRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the next update clears it, and so does Windows' temp cleanup.
        }
    }

    /// <summary>
    /// Does the setup's version resource name LinFan and <paramref name="version"/>? Inno fills it from <c>AppName</c> and
    /// <c>AppVersion</c>, and the Authenticode signature covers it. SignPath Foundation signs many projects under one
    /// name, so this is what refuses another project's signed setup, or an older signed LinFan setup put up under this
    /// release's name.
    /// </summary>
    internal static bool IsLinFanSetup(string path, string version)
    {
        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            return string.Equals(info.ProductName?.Trim(), "LinFan", StringComparison.Ordinal)
                && string.Equals(info.ProductVersion?.Trim(), version, StringComparison.Ordinal);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private static PublisherSignature DefaultSignature(string path) =>
        OperatingSystem.IsWindows() ? AuthenticodeCheck.Check(path) : PublisherSignature.Untrusted;

    private static async Task<bool> DefaultRunSetup(string path)
    {
        Process? setup;
        try
        {
            setup = Process.Start(new ProcessStartInfo(path, SetupArguments)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path),
            });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
        if (setup is null)
            return false;
        using (setup)
            await setup.WaitForExitAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Installed by LinFan's setup into the folder this GUI runs from (<c>{app}\App</c>)? A ZIP or script install, a
    /// second copy or a dev build must not run a setup that installs somewhere else. Nor a GUI that runs elevated
    /// („Run as administrator“, UAC off): the setup would inherit its token, and with no unelevated user left the
    /// relaunched GUI would run with admin rights too.
    /// </summary>
    private static bool InstalledBySetup() => OperatingSystem.IsWindows() && !RunsElevated() && SetupLocationMatches();

    [SupportedOSPlatform("windows")]
    private static bool RunsElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    [SupportedOSPlatform("windows")]
    private static bool SetupLocationMatches()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(UninstallKey);
            if (key?.GetValue("InstallLocation") is not string location || location.Length == 0)
                return false;
            string installed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
            string ours = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")));
            return string.Equals(installed, ours, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.Security.SecurityException or ArgumentException)
        {
            return false;
        }
    }
}
