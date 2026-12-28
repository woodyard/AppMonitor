using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Networking;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Providers;

/// <summary>
/// What keeps the take-over (<see cref="ReplaceAsync"/>: uninstall, then install) from costing the device the application:
/// the replacement is fetched, or at least asked for, before anything is removed; whoever keeps the update is told right
/// before the removal; and an application that is gone after a failed install is installed again with a plain
/// <c>winget install</c> (<see cref="InstallOwedAsync"/>), since <c>winget upgrade</c> has nothing left to upgrade.
/// </summary>
public sealed partial class WingetProvider
{
    // ---------------------------------------------------------------- the replacement, before the removal

    /// <summary>What the attempt to download the replacement says about going on (see <see cref="JudgeReplacementDownload"/>).</summary>
    internal enum ReplacementDownload
    {
        /// <summary>The installer was downloaded and its hash checked.</summary>
        Ready,
        /// <summary>This installer, or this winget, cannot be downloaded ahead: only the server can be asked.</summary>
        NotPossible,
        /// <summary>The download failed: nothing may be removed.</summary>
        Failed,
    }

    /// <summary>winget's "Download for offline installation is prohibited" (0x8A15006C): the manifest forbids <c>winget download</c>, not the install.</summary>
    internal const int ExitDownloadProhibited = unchecked((int)0x8A15006C);

    /// <summary>winget's "Invalid command line arguments" (0x8A150002): a winget without the <c>download</c> command, or global arguments it does not take there.</summary>
    internal const int ExitInvalidArguments = unchecked((int)0x8A150002);

    /// <summary>
    /// Whether the take-over may go on after it tried to download the replacement. Pure, so the rule is testable. An
    /// installer that was downloaded and verified but could not be put where winget looks for it counts as downloaded: the
    /// server has it, and winget downloads it again. A package that cannot be downloaded ahead (MSIX and Store installers,
    /// a manifest that forbids it, a winget without the command) would otherwise never be taken over.
    /// </summary>
    internal static ReplacementDownload JudgeReplacementDownload(InstallerPrefetchResult result) =>
        result.Success || result.Downloaded ? ReplacementDownload.Ready
        : result.NotApplicable || result.ExitCode is ExitDownloadProhibited or ExitInvalidArguments ? ReplacementDownload.NotPossible
        : ReplacementDownload.Failed;

    /// <summary>
    /// Whether the installer <paramref name="update"/> carries from an earlier download is the very one the take-over
    /// installs: in winget's folder for this id and version, under the SHA-256 <c>winget show</c> names (when it names one).
    /// Pure; that the file is still there is the caller's check.
    /// </summary>
    internal static bool IsPrefetchOf(PendingUpdate update, string wingetId, string? version, string? expectedHash)
    {
        if (string.IsNullOrWhiteSpace(update.PrefetchedInstallerPath) || !WingetPrefetch.IsNameableVersion(version)) return false;
        var folder = Path.GetFileName(Path.GetDirectoryName(update.PrefetchedInstallerPath));
        var hash = Path.GetFileName(update.PrefetchedInstallerPath);
        return string.Equals(folder, WingetPrefetch.TempFolderName(wingetId, version!), StringComparison.OrdinalIgnoreCase)
               && WingetPrefetch.IsHashName(hash)
               && (expectedHash is null || string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Makes as sure as can be, before anything is removed, that the replacement can be installed: its installer is downloaded
    /// into winget's own download folder, where the install step finds it (<see cref="DownloadAheadAsync"/>, with that step's
    /// <paramref name="filter"/> and arguments), unless the update already carries it. An installer that cannot be downloaded
    /// ahead - winget streams an MSIX package - is only asked for (<see cref="AskForInstallerAsync"/>). <c>Stop</c> is the
    /// result to return with nothing removed; <c>Downloaded</c> the file downloaded here, for the caller to delete when
    /// winget left it.
    /// </summary>
    /// <param name="show">The <c>winget show</c> output that named the installer.</param>
    private async Task<(InstallResult? Stop, string? Downloaded)> SecureReplacementAsync(AppPolicy app, PendingUpdate update, ExecutionContextInfo context,
        string winget, string wingetId, string sourceName, string filter, string show, string prefix, IProgress<string>? progress, CancellationToken ct)
    {
        // The version winget will install, which names its download folder; the scan's may be an older one by now.
        var version = ParseShowVersion(show) ?? update.AvailableVersion;
        if (!WingetPrefetch.IsStreamedInstaller(ParseInstallerType(show)) && WingetPrefetch.IsNameableVersion(version))
        {
            if (IsPrefetchOf(update, wingetId, version, WingetPrefetch.ParseInstallerSha256(show)) && File.Exists(update.PrefetchedInstallerPath))
            {
                _logger.LogInformation("{AppId}: the installer of '{WingetId}' {Version} was already downloaded ahead: {Path}", app.AppId, wingetId, version, update.PrefetchedInstallerPath);
                return (null, null);
            }
            var download = await DownloadAheadAsync(app, winget, wingetId, version!, sourceName, filter,
                WingetPrefetch.SelectionArguments(update.WingetExtraArgs ?? app.WingetExtraArgs), context, progress, ct).ConfigureAwait(false);
            switch (JudgeReplacementDownload(download))
            {
                case ReplacementDownload.Ready:
                    if (!download.Success)
                        _logger.LogInformation("{AppId}: the installer of '{WingetId}' {Version} can be downloaded; winget downloads it again for the install: {Message}", app.AppId, wingetId, version, download.Message);
                    return (null, download.Success ? download.FilePath : null);
                case ReplacementDownload.Failed:
                    var message = $"{prefix} The new installer could not be downloaded, so nothing was removed and the current install was left in place. {download.Message}";
                    _logger.LogWarning("{AppId}: {Message}", app.AppId, message);
                    return (InstallResult.Fail(message, download.ExitCode == 0 ? -1 : download.ExitCode) with { NetworkUnavailable = download.NetworkUnavailable }, null);
                default:
                    _logger.LogInformation("{AppId}: the installer of '{WingetId}' {Version} cannot be downloaded ahead ({Message}); only checking that its server has it.", app.AppId, wingetId, version, download.Message);
                    break;
            }
        }

        if (!Uri.TryCreate(ParseInstallerUrl(show), UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
            return (null, null);
        var answer = await AskForInstallerAsync(url, ct).ConfigureAwait(false);
        _logger.LogInformation("{AppId}: asked for the installer of '{WingetId}' {Version} at {Url}: {Answer}", app.AppId, wingetId, version, url, answer);
        if (answer is InstallerAnswer.Unknown) return (null, null);
        var refusal = answer == InstallerAnswer.Missing
            ? $"{prefix} The download server does not have the new installer ({url}), so nothing was removed and the current install was left in place."
            : $"{prefix} The network was unavailable: the download server {url.Host} could not be reached, so nothing was removed and the current install was left in place.";
        _logger.LogWarning("{AppId}: {Message}", app.AppId, refusal);
        return (InstallResult.Fail(refusal) with { NetworkUnavailable = answer == InstallerAnswer.Unreachable }, null);
    }

    /// <summary>What a request for the installer said (see <see cref="AskForInstallerAsync"/>).</summary>
    internal enum InstallerAnswer
    {
        /// <summary>The server has it, or answered in a way that proves nothing; the take-over goes on.</summary>
        Unknown,
        /// <summary>The server says there is no such file (404, 410).</summary>
        Missing,
        /// <summary>No connection to the server.</summary>
        Unreachable,
    }

    /// <summary>Replaces the request of <see cref="AskForInstallerAsync"/>; a test that scripts winget without it sends none.</summary>
    internal Func<Uri, CancellationToken, Task<InstallerAnswer>>? InstallerRequest { get; init; }

    /// <summary>
    /// Asks the download server for the first byte of the installer, through the configured proxy. Only two answers stop a
    /// take-over: the file is not there, or the server cannot be reached. Everything else (an access error, a server that
    /// treats this client differently from winget, a certificate problem) says nothing about winget's own download. Never
    /// throws, except for cancellation by <paramref name="ct"/>.
    /// </summary>
    private async Task<InstallerAnswer> AskForInstallerAsync(Uri url, CancellationToken ct)
    {
        if (InstallerRequest is { } scripted) return await scripted(url, ct).ConfigureAwait(false);
        if (LookupRunner is not null || InstallRunner is not null) return InstallerAnswer.Unknown;
        try
        {
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 10, ConnectTimeout = TimeSpan.FromSeconds(30), UseCookies = false };
            if (ProxyAddress.Create(_options.ProxyUrl, _logger, useDefaultCredentials: true) is { } proxy)
            {
                handler.Proxy = proxy;
                handler.UseProxy = true;
            }
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(WebProvider.UserAgent);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return JudgeInstallerAnswer(response.StatusCode, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "The request for {Url} failed", url);
            return JudgeInstallerAnswer(null, ex);
        }
    }

    /// <summary>The meaning of a status code or of a failed request (see <see cref="AskForInstallerAsync"/>). Pure.</summary>
    internal static InstallerAnswer JudgeInstallerAnswer(HttpStatusCode? status, Exception? failure) => failure switch
    {
        null => status is HttpStatusCode.NotFound or HttpStatusCode.Gone ? InstallerAnswer.Missing : InstallerAnswer.Unknown,
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError } => InstallerAnswer.Unreachable,
        HttpRequestException { InnerException: SocketException } => InstallerAnswer.Unreachable,
        TaskCanceledException { InnerException: TimeoutException } => InstallerAnswer.Unreachable,
        _ => InstallerAnswer.Unknown,
    };

    /// <summary>Deletes the installer a take-over downloaded when winget did not take it. Never throws.</summary>
    private void DiscardReplacementDownload(AppPolicy app, string? path)
    {
        if (path is null || !File.Exists(path)) return;
        try
        {
            if (WingetPrefetch.DeleteInstaller(path)) _logger.LogInformation("{AppId}: winget did not use the installer downloaded ahead; deleted {Path}", app.AppId, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogDebug(ex, "Could not delete {Path}", path); }
    }

    // ---------------------------------------------------------------- what is owed

    /// <summary>Tells the keeper of the update (see <see cref="ProviderOptions.ReinstallOwedChanged"/>). A failure to do so never stops the install.</summary>
    private async Task TellReinstallOwedAsync(AppPolicy app, OwedReinstall? owed)
    {
        if (_options.ReinstallOwedChanged is not { } changed) return;
        try { await changed(owed).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning(ex, "{AppId}: could not record that the application {Change}", app.AppId, owed is null ? "is still installed" : "is about to be removed"); }
    }

    /// <summary>
    /// The install after the old copy is gone, and what the device shows afterwards. <paramref name="Result"/> is winget's
    /// own answer; <paramref name="Failure"/> says why the application is not verifiably installed (null when it is).
    /// </summary>
    private sealed record InstallOverNothing(InstallResult Result, string? Version, string? ProvisionedFamily, string? Failure);

    /// <summary>
    /// Runs the install step for an application that is not installed: <c>--scope machine</c> as LocalSystem (with
    /// <paramref name="systemInstallerType"/>); in the user context <c>--scope user</c> first and
    /// <c>--installer-type msix</c> second (an MSIX installer declares no scope, so "--scope user" alone would miss it),
    /// never unfiltered, so a machine-wide installer is never started in the user's session. Then reads what is installed.
    /// </summary>
    private async Task<InstallOverNothing> InstallOverNothingAsync(AppPolicy app, PendingUpdate update, ExecutionContextInfo context, string winget,
        string wingetId, string sourceName, Lazy<Task<bool>>? msixOnly, string? systemInstallerType, IProgress<string>? progress, CancellationToken ct)
    {
        var step = await RunInstallStepAsync(app, update, context, winget, wingetId, sourceName, force: false, systemScope: true, progress, ct,
            msixOnly, systemInstallerType).ConfigureAwait(false);
        var install = step.Run;
        // Never reported as "no applicable installer": the old install is gone, so no fallback may run for another id.
        if (install.Started && !install.TimedOut && step.NoPerUserInstaller)
            return Missing(InstallResult.Fail(MachineOnlyMessage(wingetId)));
        if (!install.Started) return Missing(InstallResult.Fail(install.StartFailure ?? "winget could not be started"));
        if (install.TimedOut) return Missing(InstallResult.Fail($"winget install timed out after {_options.InstallTimeout.TotalMinutes:0} minutes and was terminated"));

        var result = InterpretWingetExitCode(install.ExitCode, install);
        var version = await ReadVersionAfterAsync(app, context, winget, wingetId, sourceName, ct).ConfigureAwait(false);

        // An MSIX package provisioned as LocalSystem: SYSTEM's winget listing may not show it (it is registered for nobody
        // yet), so the package registrations on the device decide then. The family is what the signed-in users' tray agents
        // register right away (InstallResult.ProvisionedPackageFamilyName).
        string? family = null;
        if (context.IsSystem && systemInstallerType is not null && result.Success)
        {
            var msix = await ReadProvisionedMsixAsync(app, winget, wingetId, sourceName, update.AvailableVersion, ct).ConfigureAwait(false);
            family = msix.Family;
            // The package registrations win over SYSTEM's listing even when that shows a version: as SYSTEM winget lists a
            // provisioned bundle with the bundle's own version (PowerShell 7.7: "MSIX\Microsoft.PowerShell_2026.1110.418.0_
            // neutral_~_8wekyb3d8bbwe", 2026.1110.418.0 for package 7.7.0.0, CPC-hsk-HSNE00X 2026-11-12).
            if (msix.Version is not null && !string.Equals(version, msix.Version, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("{AppId}: winget's machine-scope listing shows {Listed} for '{WingetId}'; the MSIX package {Family} is on the device at {Version}, which is recorded.",
                    app.AppId, version ?? "nothing", wingetId, msix.Family, msix.Version);
                version = msix.Version;
            }
        }

        // "winget says success but no version can be read" is not good enough to record a success over a removed install.
        var failure = !result.Success ? result.Message ?? $"winget exited with 0x{install.ExitCode:X8}"
            : version is null ? $"winget reported success (exit 0x{install.ExitCode:X8}) but the installed version could not be verified"
            : null;
        return new InstallOverNothing(result, version, family, failure);

        static InstallOverNothing Missing(InstallResult failed) => new(failed, null, null, failed.Message);
    }

    /// <summary>
    /// Installs an application an earlier take-over removed and could not put back (<see cref="PendingUpdate.ReinstallOwed"/>):
    /// the same package with the same type of installer as a plain <c>winget install</c>, never an upgrade, another uninstall
    /// or, in a user's session, an unscoped install. When winget lists the application after all (the user installed it, or
    /// the removal never happened) the attempt ends there with the record taken back: it may be running, and this turn did
    /// not ask for it to be closed, so its update has to take a turn of its own. A success is the application being installed
    /// again at whatever version; one below the update's is reported as <see cref="InstallResult.PartialUpgrade"/>, so that
    /// version is recorded and the update stays pending.
    /// </summary>
    private async Task<InstallResult> InstallOwedAsync(AppPolicy app, PendingUpdate update, OwedReinstall owed, ExecutionContextInfo context, string winget,
        string wingetId, string sourceName, IProgress<string>? progress, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(app.DisplayName) ? app.AppId : app.DisplayName;
        var before = await ReadInstalledAfterAsync(app, context, winget, wingetId, sourceName, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(before?.Row?.Version))
        {
            _logger.LogInformation("{AppId}: '{WingetId}' was to be installed again, but winget lists it at {Version}; it is updated as usual at its next turn.", app.AppId, wingetId, before!.Row!.Version);
            await TellReinstallOwedAsync(app, null).ConfigureAwait(false);
            return InstallResult.Fail($"{name} was to be installed again, but it is installed ({before.Row.Version}); nothing was done.") with { InstalledVersion = before.Row.Version };
        }

        // The manifest may have changed since the removal; what winget would install now decides, else what was recorded.
        var installerType = owed.InstallerType;
        string? systemInstallerType = null;
        if (context.IsSystem)
        {
            var show = await RunShowAsync(winget, wingetId, sourceName, context, ScopeArgument(context), ct).ConfigureAwait(false);
            var plan = PlanSystemTakeOver(show.Started && !show.TimedOut, show.ExitCode, show.CombinedOutput);
            systemInstallerType = plan.Proceed ? plan.InstallerType : IsMsixInstallerType(installerType) ? "msix" : null;
        }

        _logger.LogInformation("{AppId}: '{WingetId}' was removed for its update on {Since} and is not installed; installing it again in the {Context} context.",
            app.AppId, wingetId, owed.SinceUtc?.ToLocalTime().ToString("g") ?? "an earlier attempt", context.Context);
        progress?.Report($"Installing {name} again via winget...");
        var outcome = await InstallOverNothingAsync(app, update, context, winget, wingetId, sourceName,
            new Lazy<Task<bool>>(() => Task.FromResult(IsMsixInstallerType(installerType))), systemInstallerType, progress, ct).ConfigureAwait(false);

        // Listed now and not before: it is there, whatever exit code winget ended with.
        if (outcome.Version is null || (outcome.Failure is not null && before?.NotInstalled != true))
        {
            var message = $"{name} was removed for its update and is still not installed: {outcome.Failure}";
            _logger.LogError("{AppId}: {Message}", app.AppId, message);
            // Busy and network refusals are held like any other; there is no previous version whose uninstaller could have failed.
            return InstallResult.Fail(message, outcome.Result.ExitCode).WithClassificationOf(outcome.Result) with { PreviousUninstallFailed = false, ReinstallOwed = owed };
        }

        _logger.LogInformation("{AppId}: '{WingetId}' is installed again at {Version}.", app.AppId, wingetId, outcome.Version);
        return (outcome.Result.Success ? outcome.Result : InstallResult.Ok()) with
        {
            Message = "Installed again; its previous version had been removed for this update",
            InstalledVersion = outcome.Version,
            ProvisionedPackageFamilyName = outcome.ProvisionedFamily,
            NothingInstalled = false,
            PartialUpgrade = IsStillOutdated(outcome.Version, update.AvailableVersion) && !outcome.Result.RebootRequired && !outcome.Result.AppRestartPending,
        };
    }
}
