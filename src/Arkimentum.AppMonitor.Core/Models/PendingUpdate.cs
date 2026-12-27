namespace Arkimentum.AppMonitor.Models;

/// <summary>
/// Tracked state of an update that has been detected but not yet installed. Persisted by the service and
/// mirrored to the tray agent over IPC.
/// </summary>
public sealed class PendingUpdate
{
    /// <summary>How many failures in a row are retried automatically; after that only the user's own Update tries again.</summary>
    public const int MaxAutomaticRetries = 3;

    public required string AppId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string? InstalledVersion { get; set; }
    public string? AvailableVersion { get; set; }
    public UpdateSource Source { get; set; }
    /// <summary>Resolved to System or User (never Auto).</summary>
    public InstallContext Context { get; set; }
    /// <summary>Owner SID for user-context updates.</summary>
    public string? UserSid { get; set; }
    public UpdateState State { get; set; } = UpdateState.Available;

    public DateTimeOffset FirstDetectedUtc { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
    public DateTimeOffset? DeadlineUtc { get; set; }
    public DateTimeOffset? DeferredUntilUtc { get; set; }
    public DateTimeOffset? LastNotifiedUtc { get; set; }
    /// <summary>When set, blocking processes will be terminated at this time.</summary>
    public DateTimeOffset? ForceCloseAtUtc { get; set; }
    /// <summary>
    /// When the countdown to <see cref="ForceCloseAtUtc"/> began, which is when the user was told of it; means nothing without
    /// that time. The service honours a countdown only when it was awake for all of it
    /// (<c>PolicyEngine.ClearLostCountdown</c>). Added after 1.1.60; a countdown without it is announced again.
    /// </summary>
    public DateTimeOffset? ForceCloseSinceUtc { get; set; }
    /// <summary>
    /// Set when a user pressed "Close apps and update" (added after 1.1.1; older state files simply lack it).
    /// The tray closes and then kills what it can reach in its own session; whatever still blocks is elevated or
    /// in another session, so the service - running as LocalSystem - terminates it instead of prompting again,
    /// which is what used to make the dialog reappear forever. Cleared when the install finishes or fails.
    /// The time is the user's click, and it covers only the processes that were running then
    /// (<see cref="Native.CloseRequestScope"/>): when one started since is in the way, the user is asked again and this is cleared.
    /// </summary>
    public DateTimeOffset? ForceCloseRequestedUtc { get; set; }
    /// <summary>
    /// When the user was last asked again because a process started after their "Close apps and update" was in the way. A
    /// renewed click that is overtaken the same way ends the attempt instead of asking forever (see
    /// <c>PolicyEngine.IsCloseRequestOvertakenAgain</c>, which also says when this no longer counts). Added after 1.1.60; a
    /// state file or an IPC message without it means the user was not asked again.
    /// </summary>
    public DateTimeOffset? CloseAskedAgainUtc { get; set; }
    public DateTimeOffset? InstalledAtUtc { get; set; }

    /// <summary>
    /// The install read the new version back from the same source the scan uses (winget listing, Uninstall key or
    /// version file). A later scan that shows a lower version is then a real change on the device, not a stale reading,
    /// and the post-install grace period does not apply.
    /// </summary>
    public bool InstallVerified { get; set; }

    /// <summary>
    /// The install ran nothing because the product was already at the target version (see
    /// <see cref="InstallResult.NothingInstalled"/>). A scan that still offers that same version disagrees with the
    /// install's own reading, and installing again cannot settle it, so the update is not offered again until a newer
    /// version appears. Added after 1.1.39; a state file or an IPC message without it means false.
    /// </summary>
    public bool NothingToInstall { get; set; }

    // ---- progress of a running install (added after 1.1.41; an older service leaves them null, the tray then shows
    // the plain "Installing" bar). Set while State is Installing and cleared when the install ends; not meaningful
    // in a state file read back after a restart. ----

    /// <summary>When the installer was started for the current attempt.</summary>
    public DateTimeOffset? InstallStartedUtc { get; set; }

    /// <summary>The step the running install is in; null when unknown or not installing.</summary>
    public InstallPhase? InstallPhase { get; set; }

    /// <summary>Bytes of the installer downloaded so far, when the agent can see the download; null otherwise.</summary>
    public long? DownloadedBytes { get; set; }

    /// <summary>The installer's size, when the download server announced it; null otherwise.</summary>
    public long? DownloadTotalBytes { get; set; }

    /// <summary>
    /// How long installs of this application have usually taken on this device (from the install history), so the
    /// tray can say "usually about 4 minutes"; null when no earlier install was timed.
    /// </summary>
    public int? ExpectedInstallSeconds { get; set; }

    /// <summary>The installer asked for a reboot; the version on disk may lag until then.</summary>
    public bool RebootPending { get; set; }

    /// <summary>
    /// The install staged the new version, and Windows finishes it the next time the application starts (see
    /// <see cref="InstallResult.AppRestartPending"/>): until then the scan still reads the old version. The update is
    /// not offered again for that version while this holds, because another install would only stage it again (see
    /// <c>PolicyEngine.Merge</c>). Added after 1.1.44; a state file or an IPC message without it means false.
    /// </summary>
    public bool AppRestartPending { get; set; }

    public bool Mandatory { get; set; }
    public int DeferralCount { get; set; }
    public int MaxDeferrals { get; set; }
    public bool AutoInstall { get; set; }
    public bool ForceCloseAtDeadline { get; set; }
    public int CloseGracePeriodMinutes { get; set; }
    public List<int> DeferralOptionsMinutes { get; set; } = [];
    /// <summary>Configured process names that must be closed.</summary>
    public List<string> ProcessNames { get; set; } = [];
    /// <summary>Process names currently detected running (subset of <see cref="ProcessNames"/>).</summary>
    public List<string> BlockingProcesses { get; set; } = [];
    /// <summary>
    /// Per-instance detail for <see cref="BlockingProcesses"/> as the service (SYSTEM) sees them, so the tray can
    /// tell the user which of them it cannot close itself. Optional (added after 1.1.1): an older service leaves
    /// it empty and the dialog falls back to the bare names.
    /// </summary>
    public List<BlockingProcessInfo> BlockingDetails { get; set; } = [];
    public string? LastError { get; set; }
    public int FailureCount { get; set; }
    /// <summary>
    /// When the last install of this update failed. An automatic retry of the same version waits at least
    /// <c>PolicyEngine.AutomaticRetryInterval</c> from then (see <c>PolicyEngine.Merge</c>); "Install now" retries at once.
    /// Added after 1.1.46; a state file or an IPC message without it means no wait.
    /// </summary>
    public DateTimeOffset? FailedAtUtc { get; set; }
    /// <summary>
    /// The last attempt found Windows Installer busy with another installation (the wait at the install turn ran out, or
    /// the installer was refused with MSI 1618, see <see cref="InstallResult.InstallerBusy"/>): no automatic install,
    /// close prompt or forced close before this time (see <c>PolicyEngine.Decide</c>). Not a failure and not a deferral -
    /// <see cref="FailureCount"/> and the deferral fields are untouched; "Install now" and a newer version clear it.
    /// Added after 1.1.48; a state file or an IPC message without it means no wait.
    /// </summary>
    public DateTimeOffset? InstallerBusyUntilUtc { get; set; }

    /// <summary>
    /// When the current run of attempts that found Windows Installer busy began (see <see cref="InstallerBusyUntilUtc"/>);
    /// null when there is none. Added after 1.1.60, like <see cref="InstallerBusyRefusals"/>.
    /// </summary>
    public DateTimeOffset? InstallerBusySinceUtc { get; set; }

    /// <summary>How many attempts in a row found Windows Installer busy (see <see cref="InstallerBusyUntilUtc"/>).</summary>
    public int InstallerBusyRefusals { get; set; }

    /// <summary>
    /// The check at the last install turn found winget's package mislabeled: the installer it would run carries
    /// <see cref="MislabeledInstallerVersion"/>, the installed version, not <see cref="AvailableVersion"/>
    /// (Microsoft.VisualStudioCode 1.142.0 with the 1.141.2 installers, October 2026). Nothing was closed or started; no
    /// automatic install, close prompt or forced close before this time (see <c>PolicyEngine.Decide</c>), and every turn
    /// checks again, so a corrected package (same version label, another installer URL) installs at the next one. Not a
    /// failure: <see cref="FailureCount"/> is untouched. "Install now" and a newer version clear it. Added in 1.1.51; a state
    /// file or an IPC message without it means no hold.
    /// </summary>
    public DateTimeOffset? MislabeledUntilUtc { get; set; }

    /// <summary>The version the mislabeled package's installer carries (see <see cref="MislabeledUntilUtc"/>), for the tray's card.</summary>
    public string? MislabeledInstallerVersion { get; set; }

    /// <summary>
    /// The <see cref="AvailableVersion"/> winget refused to install over the installed copy because its installer is of
    /// another type ("the install technology is different", 0x8A15008E; see <see cref="InstallResult.TechnologyMismatch"/>),
    /// while the take-over (<see cref="WingetReplaceOnMismatch"/>) was off. PowerShell 7.7.0 (November 2026) ships only as
    /// MSIX; devices have the MSI. No automatic install, close prompt or forced close for that version while this holds
    /// (see <see cref="IsHeldAsTechnologyMismatch"/>); no time limit, since every attempt would be refused the same way. A
    /// newer version, the take-over being switched on, or the user's own "Update" ends it. Not a failure:
    /// <see cref="FailureCount"/> is untouched. Added after 1.1.55; a state file or an IPC message without it means no hold.
    /// </summary>
    public string? TechnologyMismatchVersion { get; set; }

    /// <summary>
    /// The last attempt could not reach the download server (<see cref="InstallResult.NetworkUnavailable"/>): no automatic
    /// install, close prompt or forced close before this time (see <c>PolicyEngine.Decide</c>). Not a failure;
    /// <see cref="LastError"/> says what happened. "Update" and a newer version clear it. Added after 1.1.58; a state file or
    /// an IPC message without it means no wait.
    /// </summary>
    public DateTimeOffset? NetworkRetryUtc { get; set; }

    /// <summary>When the current run of network refusals began (see <see cref="NetworkRetryUtc"/>); null when there is none.</summary>
    public DateTimeOffset? NetworkUnavailableSinceUtc { get; set; }

    /// <summary>How many attempts in a row the network refused (see <see cref="NetworkRetryUtc"/>).</summary>
    public int NetworkRefusals { get; set; }

    /// <summary>
    /// Executables (full image paths) the installer refused to run beside (<see cref="InstallResult.ProcessesInUsePaths"/>),
    /// learned at the last refused attempt. They are part of <see cref="ProcessNames"/> as path entries (see
    /// <c>Native.ProcessSelector</c>), so the install turn asks for them to be closed like the configured processes, and
    /// closes only those very executables. Cleared with a newer version and an installed update. Added after 1.1.58.
    /// </summary>
    public List<string> InUseProcessPaths { get; set; } = [];

    /// <summary>
    /// The last attempt's installer refused to run while processes used its files (<see cref="InstallResult.ProcessesInUse"/>):
    /// no automatic install before this time (see <c>PolicyEngine.Decide</c>); a close prompt for them is still allowed.
    /// Not a failure. "Update" and a newer version clear it. Added after 1.1.58; a state file without it means no wait.
    /// </summary>
    public DateTimeOffset? InUseRetryUtc { get; set; }

    /// <summary>How many attempts in a row the installer refused for processes in use (see <see cref="InUseRetryUtc"/>).</summary>
    public int InUseRefusals { get; set; }

    /// <summary>
    /// The installed version whose uninstaller failed when winget ran it before the update's installer
    /// (<see cref="InstallResult.PreviousUninstallFailed"/>). While that version is still the installed one the failed update
    /// is not retried automatically and stays out of "Update all" (see <see cref="NeedsManualUninstall"/>); its own Update
    /// button still tries. Cleared by a newer available version and an installed update. Added after 1.1.58.
    /// </summary>
    public string? UninstallFailedVersion { get; set; }

    /// <summary>
    /// The application was removed by the take-over and is still to be installed again (see <see cref="OwedReinstall"/>):
    /// <see cref="InstalledVersion"/> is then the version that was there before. A scan that finds nothing installed keeps the
    /// update, and every attempt is a plain <c>winget install</c>. Ends when the application is installed again or some days
    /// later (<c>OwedReinstalls</c>). Added after 1.1.60; a state file or an IPC message without it means nothing is owed.
    /// </summary>
    public OwedReinstall? ReinstallOwed { get; set; }

    // ---- a per-user install whose outcome the service did not hear (added after 1.1.60; a state file or an IPC message
    // without them means none was interrupted) ----

    /// <summary>
    /// The request (<c>RunUserInstallMessage.RequestId</c>) of the last install the user's tray agent was asked for, kept
    /// until its outcome is known: a result that arrives after the connection was lost is recognised by it.
    /// </summary>
    public string? UserInstallRequestId { get; set; }

    /// <summary>
    /// The tray agent went away during the install (sign-out, crash, a lost connection), so it may have finished or not. No
    /// automatic install, close prompt or forced close until a check begun after this time has looked
    /// (<c>PolicyEngine.Merge</c>), or the agent has delivered its result after all. Not a failure; "Update" and a newer
    /// version clear it.
    /// </summary>
    public DateTimeOffset? InterruptedAtUtc { get; set; }

    /// <summary>How many installs were interrupted like that since the last one that ended (<c>PolicyEngine.HoldsForInterruption</c>).</summary>
    public int Interruptions { get; set; }

    /// <summary>
    /// What has to be closed before this update installs: <see cref="ProcessNames"/>, or - while the application is removed
    /// (<see cref="ReinstallOwed"/>) and so nothing of it is in the way - only the executables an installer itself refused to
    /// run beside (<see cref="InUseProcessPaths"/>).
    /// </summary>
    public IReadOnlyList<string> ProcessesToClose() => ReinstallOwed is null ? ProcessNames : InUseProcessPaths;

    /// <summary>
    /// Set while this update holds the install turn and waits for another installation to release Windows Installer,
    /// before anything is closed or started; the tray's card says so. Cleared when the wait ends. Not meaningful in a
    /// state file read back after a restart. Added after 1.1.48; an older service leaves it null.
    /// </summary>
    public DateTimeOffset? WaitingForInstallerSinceUtc { get; set; }

    // ---- the installer downloaded ahead of the close prompt (added after 1.1.58; a state file or an IPC message without
    // them means nothing was downloaded ahead). When the application is running at the install turn, winget downloads the
    // installer first (winget download, into winget's own download folder under the installer's SHA-256) and the user is
    // asked to close the application only once it is on disk; the install then finds the file and does not download again.

    /// <summary>
    /// Set while the installer is being downloaded ahead of the close prompt (the update holds its install turn; nothing is
    /// closed or installed yet). The tray's card says so, with the download's progress. Cleared when the download ends; not
    /// meaningful in a state file read back after a restart.
    /// </summary>
    public DateTimeOffset? PrefetchingSinceUtc { get; set; }

    /// <summary>The <see cref="AvailableVersion"/> whose installer was downloaded ahead (see <see cref="PrefetchedInstallerPath"/>).</summary>
    public string? PrefetchedVersion { get; set; }

    /// <summary>
    /// Where the installer downloaded ahead lies: winget's download folder for the package and version, under the installer's
    /// SHA-256 as its name - the name winget looks for before it downloads. Only this file is ever deleted by the agent.
    /// </summary>
    public string? PrefetchedInstallerPath { get; set; }

    /// <summary>When the installer was downloaded ahead; a download older than <c>PolicyEngine.PrefetchMaxAge</c> is not relied on.</summary>
    public DateTimeOffset? PrefetchedAtUtc { get; set; }

    /// <summary>
    /// The <see cref="AvailableVersion"/> for which downloading ahead failed or does not apply (an MSIX package winget installs
    /// by streaming, a package winget cannot show): that version is closed for and installed as before, with winget
    /// downloading after the close, and the download is not tried again at every turn. A newer version tries again.
    /// </summary>
    public string? PrefetchSkippedVersion { get; set; }

    /// <summary>Set when the user chose "Dismiss" on a non-mandatory update; re-notified after the interval.</summary>
    public bool Dismissed { get; set; }
    /// <summary>
    /// Set once the user has been told this update exists. In <see cref="NotificationMode.Quiet"/> that toast is shown
    /// only once per update, so this flag - not <see cref="LastNotifiedUtc"/>, which deferrals and prompts also move -
    /// decides whether the availability toast may be shown again. Reset when a new version supersedes this one.
    /// </summary>
    public bool Announced { get; set; }
    /// <summary>Set when the user asked to install; keeps the intent alive while blocking apps are being closed.</summary>
    public bool InstallRequested { get; set; }
    /// <summary>
    /// When the user chose this one update to go first (its card's Update button, a toast's Install now, Close apps and
    /// update; not "Update all"): it takes the next install turn ahead of every other queued update, earlier choices
    /// first. Lives and ends with <see cref="InstallRequested"/>.
    /// </summary>
    public DateTimeOffset? PrioritizedUtc { get; set; }

    // installer plan (so the tray agent can perform user-context installs)
    /// <summary>The winget id the update was detected under.</summary>
    public string? WingetId { get; set; }
    /// <summary>Every configured winget id alternative for this app ("A;B"); the installer falls back through them.</summary>
    public string? WingetIdAlternatives { get; set; }
    public string? WingetSourceName { get; set; }
    public string? WingetExtraArgs { get; set; }
    /// <summary>Opt-in take-over (uninstall + install) when winget refuses the upgrade with a technology mismatch.</summary>
    public bool WingetReplaceOnMismatch { get; set; }
    /// <summary>
    /// winget does not correlate the installed product with any package (see <see cref="UpdateCheckResult.WingetUncorrelated"/>):
    /// <c>winget upgrade</c> would answer "not installed", so the install runs <c>winget install</c> for
    /// <see cref="WingetId"/> and is verified by re-reading the registry. Added after 1.1.37; a state file or an IPC
    /// message without it means false.
    /// </summary>
    public bool WingetUncorrelated { get; set; }
    public string? DownloadUrl { get; set; }
    public string? InstallerArgs { get; set; }
    public InstallerType InstallerType { get; set; }
    public string? Sha256 { get; set; }

    /// <summary>
    /// Where the tray finds the application's icon: the matched uninstall entry's raw <c>DisplayIcon</c> (<c>path,index</c>,
    /// environment variables unexpanded) or an executable found for it. Display only; null when the scan found nothing,
    /// and then the tray falls back to App Paths, an MSIX logo or a monogram. Added after 1.1.31; older state lacks it.
    /// </summary>
    public string? IconPath { get; set; }

    /// <summary>
    /// Whether the user may defer the update right now. False while a deferral is still running: deferring again
    /// before it has expired would only extend it and use up another of the allowed deferrals, so the tray, the toast
    /// and the close-apps prompt hide the buttons and the service refuses the request until the period is over.
    /// </summary>
    public bool CanDefer(DateTimeOffset now)
    {
        if (State is UpdateState.Installing or UpdateState.Installed or UpdateState.Scheduled) return false;
        if (IsPastDeadline(now)) return false;
        if (IsDeferred(now)) return false;
        return MaxDeferrals <= 0 || DeferralCount < MaxDeferrals;
    }

    public bool IsPastDeadline(DateTimeOffset now) => Mandatory && DeadlineUtc is { } d && now >= d;

    public bool IsDeferred(DateTimeOffset now) => DeferredUntilUtc is { } u && now < u;

    /// <summary>True while an automatic attempt waits out a busy Windows Installer (see <see cref="InstallerBusyUntilUtc"/>).</summary>
    public bool IsHeldForInstaller(DateTimeOffset now) => InstallerBusyUntilUtc is { } u && now < u;

    /// <summary>True while an automatic attempt waits for the network (see <see cref="NetworkRetryUtc"/>).</summary>
    public bool IsHeldForNetwork(DateTimeOffset now) => NetworkRetryUtc is { } u && now < u;

    /// <summary>True while an automatic install waits after an installer refused for processes in use (see <see cref="InUseRetryUtc"/>).</summary>
    public bool IsHeldForProcessesInUse(DateTimeOffset now) => InUseRetryUtc is { } u && now < u;

    /// <summary>
    /// True while nobody knows whether an interrupted install finished (see <see cref="InterruptedAtUtc"/>). A time in the
    /// future does not hold: the clock was set back, and no check would count as begun after it.
    /// </summary>
    public bool IsHeldAsInterrupted(DateTimeOffset now) => InterruptedAtUtc is { } at && at <= now;

    /// <summary>
    /// True while the installed version is the one whose uninstaller failed (see <see cref="UninstallFailedVersion"/>):
    /// only the user's own Update for this update tries again.
    /// </summary>
    public bool NeedsManualUninstall() =>
        UninstallFailedVersion is { } broken && !string.IsNullOrWhiteSpace(InstalledVersion)
        && Versioning.VersionComparer.Compare(broken, InstalledVersion) == 0;

    /// <summary>True while an automatic attempt waits for winget's package to be corrected (see <see cref="MislabeledUntilUtc"/>).</summary>
    public bool IsHeldAsMislabeled(DateTimeOffset now) => MislabeledUntilUtc is { } u && now < u;

    /// <summary>
    /// True while winget's refusal of <see cref="AvailableVersion"/> for its installer type holds the update (see
    /// <see cref="TechnologyMismatchVersion"/>): the refused version is still the one offered and the take-over is off.
    /// </summary>
    public bool IsHeldAsTechnologyMismatch() =>
        TechnologyMismatchVersion is { } refused && !WingetReplaceOnMismatch
        && !string.IsNullOrWhiteSpace(AvailableVersion)
        && Versioning.VersionComparer.Compare(refused, AvailableVersion) == 0;

    public bool IsActive => State is not (UpdateState.Installed);

    public string Key => MakeKey(AppId, Context, UserSid);

    public static string MakeKey(string appId, InstallContext context, string? userSid) =>
        $"{appId}|{context}|{(context == InstallContext.User ? userSid ?? "-" : "-")}";

    public PendingUpdate Clone()
    {
        var c = (PendingUpdate)MemberwiseClone();
        c.DeferralOptionsMinutes = [.. DeferralOptionsMinutes];
        c.ProcessNames = [.. ProcessNames];
        c.BlockingProcesses = [.. BlockingProcesses];
        c.InUseProcessPaths = [.. InUseProcessPaths];
        c.BlockingDetails = [.. BlockingDetails.Select(d => d.Clone())];
        return c;
    }
}
