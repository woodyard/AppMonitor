using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Native;
using Arkimentum.AppMonitor.Versioning;

namespace Arkimentum.AppMonitor.Service.Policy;

public enum PolicyActionKind
{
    None,
    /// <summary>Send an "update available" / "deadline approaching" notification.</summary>
    Notify,
    /// <summary>Start the install now (no blocking processes, or install requested by the user).</summary>
    Install,
    /// <summary>
    /// Blocking processes are running: ask the user to close them (with countdown when forced close is scheduled) -
    /// but only when no install is ahead of this one, see <see cref="PolicyEngine.HoldPromptForTurn"/>.
    /// </summary>
    PromptClose,
    /// <summary>Grace period elapsed: queue the install; the blocking processes are closed when its turn comes.</summary>
    ForceClose,
}

/// <summary>What an update does once it holds the install lock; see <see cref="PolicyEngine.DecideAtTurn"/>.</summary>
public enum TurnAction
{
    /// <summary>Nothing is in the way: start the installer.</summary>
    Install,
    /// <summary>The user chose "Close apps and update", or deadline enforcement's grace period is over: close, then install.</summary>
    CloseAndInstall,
    /// <summary>Ask the user to close the blocking applications and give up the turn until they have.</summary>
    PromptClose,
    /// <summary>Blocked, but another queued install can start now: let it go first and stay queued.</summary>
    Yield,
    /// <summary>
    /// Processes started after the user's second "Close apps and update" in a row are in the way again: end the attempt as
    /// failed, naming them, instead of asking forever (<see cref="PolicyEngine.IsCloseRequestOvertakenAgain"/>).
    /// </summary>
    StartedAgain,
}

public readonly record struct PolicyAction(PolicyActionKind Kind, NotificationKind Notification = NotificationKind.Info)
{
    public static readonly PolicyAction None = new(PolicyActionKind.None);
}

/// <summary>A scan result together with the policy it was produced for and the user it applies to.</summary>
public sealed record ScanOutcome(UpdateCheckResult Result, AppPolicy Policy, InstallContext Context, string? UserSid)
{
    public string Key => PendingUpdate.MakeKey(Policy.AppId, Context, UserSid);
}

/// <param name="AppRestartsEnded">
/// The keys of tracked updates whose <see cref="PendingUpdate.AppRestartPending"/> this merge ended: the scan shows the
/// new version, a newer version superseded it, the hold ran out, or the application is gone. The caller clears the flag on
/// their install history entries.
/// </param>
/// <param name="InterruptedFinished">
/// The interrupted installs (<see cref="PendingUpdate.InterruptedAtUtc"/>) this scan found finished: nobody has recorded
/// them, so the caller does (history entry, cloud event).
/// </param>
public sealed record MergeSummary(int Added, int Updated, int Resolved, int Removed, IReadOnlyList<PendingUpdate> NewUpdates,
    IReadOnlyList<string>? AppRestartsEnded = null, IReadOnlyList<FinishedInstall>? InterruptedFinished = null);

/// <summary>An interrupted install that turned out to have finished: the update as it was tracked, and the version found installed.</summary>
public sealed record FinishedInstall(PendingUpdate Before, string InstalledVersion);

/// <summary>
/// Pure decision logic for update lifecycle: merging scan results into tracked state, deciding what to do on each tick,
/// and applying user actions. No I/O, fully unit-testable.
/// </summary>
public static class PolicyEngine
{
    public const int MaxAutomaticRetries = PendingUpdate.MaxAutomaticRetries;
    /// <summary>
    /// The least time between a failed install and the automatic retry of the same version (see <see cref="Merge"/>).
    /// Every scan used to retry, and scans come seconds apart when the tray asks for them (sign-in, "Check now", after
    /// an install): on H-SURFACELAP5 (2026-10-06) all three retries of a Firefox update failed within three minutes.
    /// 45 minutes is long enough that those scans no longer burn the retries, and short enough that a scheduled scan
    /// still retries at every turn even with an hourly <c>ScanIntervalMinutes</c> (the scan's time is its start, and an
    /// install fails some minutes after the scan that started it); with the default of 240 minutes every scheduled scan
    /// is past it anyway. "Install now" is not held back by it.
    /// </summary>
    public static readonly TimeSpan AutomaticRetryInterval = TimeSpan.FromMinutes(45);
    public static readonly TimeSpan InstalledRetention = TimeSpan.FromHours(24);
    public static readonly TimeSpan DeadlineWarningWindow = TimeSpan.FromHours(24);
    /// <summary>After a successful install, ignore a scan that still reports the old version for this long (pending reboot etc.).</summary>
    public static readonly TimeSpan PostInstallGrace = TimeSpan.FromHours(2);
    /// <summary>
    /// How long an install that waits for the application to restart (<see cref="PendingUpdate.AppRestartPending"/>) holds
    /// back a scan that still reads the old version. Far longer than <see cref="PostInstallGrace"/>: an application like
    /// Windows Terminal stays open for days, and installing again would only stage the same package again. The limit is
    /// a safety net for a staged package Windows never registers; after it the update is offered once more.
    /// </summary>
    public static readonly TimeSpan AppRestartPendingHold = TimeSpan.FromDays(7);
    /// <summary>
    /// How long an update waits after an attempt that found Windows Installer busy with another installation
    /// (<see cref="MarkInstallerBusy"/>) before it is tried again automatically. Such an attempt is not a failure: on
    /// H-SURFACELAP5 (2026-10-19) five MSI-based updates in a row were refused with 1618 within six minutes while
    /// something outside AppMonitor installed, and each one used up a retry and raised a "failed" toast.
    /// </summary>
    public static readonly TimeSpan InstallerBusyRetryDelay = TimeSpan.FromMinutes(10);
    /// <summary>
    /// A Windows Installer that never becomes free is reported after all, like a network that stays away
    /// (<see cref="MaxNetworkHolds"/>): once at least <see cref="MaxInstallerBusyHolds"/> attempts in a row found it busy and
    /// the first of them is <see cref="InstallerBusyLimit"/> old, the next one is a failure (history, event, toast, retry
    /// count). A hung installation, or a program that merely pretends one is running, must not hold every update back unseen.
    /// </summary>
    public const int MaxInstallerBusyHolds = 6;
    public static readonly TimeSpan InstallerBusyLimit = TimeSpan.FromHours(24);
    /// <summary>
    /// How long an update whose winget package turned out mislabeled at its install turn (<see cref="MarkMislabeled"/>)
    /// waits before the next automatic turn checks the package again. Upstream fixes take days (VS Code 1.142.0: over a
    /// week), and each check costs a <c>winget show</c>; the installer's version is read only once per installer URL.
    /// </summary>
    public static readonly TimeSpan MislabeledRetryDelay = TimeSpan.FromHours(2);
    /// <summary>
    /// How long an update waits after an attempt that could not reach the download server (<see cref="MarkNetworkUnavailable"/>)
    /// before it is tried again automatically. H-PARALLELSVM (a VM that sleeps and loses its network, November 2026): about
    /// half of all failures were 0x80072EE7/EFD/EFE/EFF/F19, each used up a retry and raised a "failed" toast, and Chrome,
    /// Acrobat Reader and Firefox ran out of their three automatic retries that way.
    /// </summary>
    public static readonly TimeSpan NetworkRetryDelay = TimeSpan.FromMinutes(30);
    /// <summary>
    /// A network that stays unavailable is reported after all: once at least <see cref="MaxNetworkHolds"/> attempts in a row
    /// were refused for it and the first of them is <see cref="NetworkHoldLimit"/> old, the next one is a failure (history,
    /// event, toast, retry count) - a download server that is gone for good (a dead URL that no longer resolves) must not be
    /// retried silently forever. Both, so a device that wakes from a long sleep is not failed by its first attempt.
    /// </summary>
    public const int MaxNetworkHolds = 6;
    public static readonly TimeSpan NetworkHoldLimit = TimeSpan.FromHours(24);
    /// <summary>
    /// How long an automatic install waits after an installer refused to run while processes used its files
    /// (<see cref="MarkProcessesInUse"/>). A close prompt for them is not held back. Long enough that tools started and
    /// ended by a script are gone; Git for Windows on CPC-hsk-HSNE00X (2026-11-20..25) refused five times for grep, cut and
    /// tail that had been left running for days.
    /// </summary>
    public static readonly TimeSpan ProcessesInUseRetryDelay = TimeSpan.FromMinutes(10);
    /// <summary>
    /// Refusals for processes in use in a row after which the next one is a failure: the processes were never seen by the
    /// install turn (they start and end between the turn's check and the installer's, or run in session 0, which no one is
    /// asked to close), so holding again would only repeat it.
    /// </summary>
    public const int MaxProcessesInUseHolds = 3;

    public static TimeSpan NotificationIntervalFor(PendingUpdate update, AppPolicy? policy, AgentSettings settings) =>
        policy?.NotificationIntervalMinutes is > 0 and var m ? TimeSpan.FromMinutes(m) : settings.NotificationInterval;

    /// <summary>The app's own notification mode when it sets one, otherwise the global mode.</summary>
    public static NotificationMode NotificationModeFor(AppPolicy? policy, AgentSettings settings) =>
        policy?.NotificationMode ?? settings.NotificationMode;

    /// <summary>
    /// Whether the "Installing ..." toast is shown when this app's install starts: the app's own choice when it makes
    /// one, otherwise the global default. Auto keeps the historical behaviour (only Reminders shows the toast).
    /// </summary>
    public static bool NotifyInstallingFor(AppPolicy? policy, AgentSettings settings) =>
        (policy?.NotifyInstalling ?? settings.DefaultNotifyInstalling) switch
        {
            NotifyInstallingMode.Always => true,
            NotifyInstallingMode.Never => false,
            _ => NotificationModeFor(policy, settings) == NotificationMode.Reminders,
        };

    /// <summary>
    /// A tray agent's answer to a user-context scan, paired with the applications it was asked about: one result per
    /// application (the first). An application the answer says nothing about was not checked, so it is left out - what is
    /// tracked for it stays - and so are results nobody asked for. The agent reports an application that is not installed as
    /// a result of its own (<see cref="UpdateCheckResult.IsInstalled"/> false), so an uninstalled one is still found. Pure.
    /// </summary>
    public static IReadOnlyList<(AppPolicy App, UpdateCheckResult Result)> AnsweredApps(IReadOnlyList<AppPolicy> asked, IReadOnlyList<UpdateCheckResult?>? results)
    {
        var answered = new List<(AppPolicy, UpdateCheckResult)>();
        foreach (var app in asked)
        {
            if (results?.FirstOrDefault(r => r is not null && string.Equals(r.AppId, app.AppId, StringComparison.OrdinalIgnoreCase)) is { } result)
                answered.Add((app, result));
        }
        return answered;
    }

    /// <summary>
    /// The tracked updates of <paramref name="app"/> in a context the scan rules out without a check, so that
    /// <see cref="Merge"/> drops them like any checked application that is gone: every one in the other context when the
    /// policy names one (a changed <see cref="AppPolicy.Context"/>); with the context on Auto, once the inventory shows the
    /// application somewhere, those where it does not show it - for users only the connected ones
    /// (<paramref name="connectedSids"/>), the others' registry is not loaded. An Auto application the inventory shows
    /// nowhere is checked in every context instead and rules nothing out. On Auto an application the take-over removed
    /// (<see cref="PendingUpdate.ReinstallOwed"/>) is not ruled out for being missing where it is still to be installed. Pure.
    /// </summary>
    public static IReadOnlyList<string> RuledOutKeys(IEnumerable<PendingUpdate> tracked, AppPolicy app, bool foundMachineWide,
        IReadOnlyCollection<string> foundForSids, IReadOnlyCollection<string> connectedSids) =>
        tracked.Where(u => string.Equals(u.AppId, app.AppId, StringComparison.OrdinalIgnoreCase) && app.Context switch
        {
            InstallContext.System => u.Context == InstallContext.User,
            InstallContext.User => u.Context == InstallContext.System,
            _ when u.ReinstallOwed is not null || (!foundMachineWide && foundForSids.Count == 0) => false,
            _ => u.Context == InstallContext.System
                ? !foundMachineWide
                : u.UserSid is { } sid && connectedSids.Contains(sid, StringComparer.OrdinalIgnoreCase) && !foundForSids.Contains(sid, StringComparer.OrdinalIgnoreCase),
        }).Select(u => u.Key).ToList();

    /// <summary>
    /// The user-context outcomes whose update the service installs already: an MSIX package provisioned for all users is
    /// offered by SYSTEM's winget and by that of every user who has it registered, and the one machine-wide install moves
    /// those registrations too. Installing both ended with a second attempt that found nothing to do, a second card and a
    /// second "Installing" toast (H-PARALLELSVM, 2026-12-27: Oh My Posh as SYSTEM, "already up to date" for the user 3 s
    /// later). The caller leaves these outcomes out of <see cref="Merge"/> and keeps their keys among the checked ones, so
    /// an update still tracked for the user goes away; should the user's copy be outdated after the machine-wide install,
    /// the next scan offers it.
    /// <para>
    /// Only when it is certain to be the same package: the service's result names the family
    /// (<see cref="UpdateCheckResult.MsixPackage"/>), and the very version the user's check found is registered for that
    /// user. A classic per-user copy next to a machine-wide one is updated on its own, as ever. And only while the
    /// machine-wide update can deliver at least the user's version (<see cref="CanStillDeliver"/>). What the user asked
    /// for, or what is already under way for them, is left alone. Pure.
    /// </para>
    /// </summary>
    public static IReadOnlyList<ScanOutcome> CoveredBySystemUpdate(IReadOnlyDictionary<string, PendingUpdate> tracked,
        IReadOnlyList<ScanOutcome> outcomes, DateTimeOffset scanStarted)
    {
        var covered = new List<ScanOutcome>();
        foreach (var o in outcomes)
        {
            if (o.Context != InstallContext.User || o.Result.Error is not null || !o.Result.UpdateAvailable) continue;
            var system = outcomes.FirstOrDefault(s => s.Context == InstallContext.System && s.Result.Error is null && s.Result.UpdateAvailable
                                                      && string.Equals(s.Policy.AppId, o.Policy.AppId, StringComparison.OrdinalIgnoreCase));
            if (system?.Result.MsixPackage is not { } package || !package.IsRegisteredFor(o.UserSid, o.Result.InstalledVersion)) continue;
            if (VersionComparer.Compare(system.Result.AvailableVersion, o.Result.AvailableVersion) < 0) continue;
            if (tracked.TryGetValue(system.Key, out var machineWide) && !CanStillDeliver(machineWide, system.Result.AvailableVersion, scanStarted)) continue;
            if (tracked.TryGetValue(o.Key, out var own)
                && (own.InstallRequested || own.ReinstallOwed is not null || own.State is UpdateState.Installing or UpdateState.WaitingForClose
                    // Installed at this very version: Merge knows why the scan still offers it (a restart pending, nothing to install).
                    || (own.State == UpdateState.Installed && SameVersionText(own.AvailableVersion, o.Result.AvailableVersion)))) continue;
            covered.Add(o);
        }
        return covered;
    }

    /// <summary>
    /// Whether the tracked machine-wide update may still bring <paramref name="offered"/> to the users' copies. Not once an
    /// attempt at that version failed, was refused for its installer type, or is done and the scan (begun afterwards)
    /// still finds the old version; a restart that an install waits for is still to come. Pure.
    /// </summary>
    private static bool CanStillDeliver(PendingUpdate u, string? offered, DateTimeOffset scanStarted)
    {
        if (!SameVersionText(u.AvailableVersion, offered)) return true; // a newer version starts over
        return u.State switch
        {
            UpdateState.Installing => true,
            UpdateState.Installed => u.AppRestartPending || u.RebootPending || u.InstalledAtUtc > scanStarted,
            UpdateState.Failed => false,
            _ => u.FailureCount == 0 && u.TechnologyMismatchVersion is null && u.MislabeledUntilUtc is null && !u.NeedsManualUninstall(),
        };
    }

    private static bool SameVersionText(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Merges scan outcomes into <paramref name="state"/>. <paramref name="checkedKeys"/> is the set of (app, context, user)
    /// combinations that were actually checked this round; tracked updates outside that set are left untouched
    /// (e.g. a user who is not logged on right now).
    /// </summary>
    public static MergeSummary Merge(IDictionary<string, PendingUpdate> state, IReadOnlyList<ScanOutcome> outcomes,
        ISet<string> checkedKeys, DateTimeOffset now)
    {
        int added = 0, updated = 0, resolved = 0, removed = 0;
        var newUpdates = new List<PendingUpdate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var answered = outcomes.Where(o => o.Result.Error is null).Select(o => o.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var restartsEnded = new List<string>();
        var finished = new List<FinishedInstall>();

        foreach (var o in outcomes)
        {
            var r = o.Result;
            var key = o.Key;
            state.TryGetValue(key, out var existing);

            // An install cut off with its tray agent: a scan begun before that read the device in the middle of it and says
            // nothing, one begun afterwards settles it, also when it could not look (the update is then simply tried again).
            if (existing is { InterruptedAtUtc: { } cutOff, State: not UpdateState.Installing })
            {
                if (now <= cutOff) { seen.Add(key); continue; }
                if (InterruptedInstallFinished(existing, r)) finished.Add(new FinishedInstall(existing.Clone(), r.InstalledVersion!));
                EndInterruptedHold(existing);
            }
            if (r.Error is not null) { seen.Add(key); continue; } // keep whatever we knew; transient failure

            // Removed by the take-over and still to be installed again (OwedReinstalls): a scan from before the removal says
            // nothing, a later one that finds the application ends the record.
            if (existing is { ReinstallOwed: not null, State: not UpdateState.Installing } && r.IsInstalled)
            {
                if (OwedReinstalls.ScanPredates(existing, now)) { seen.Add(key); continue; }
                OwedReinstalls.EndInstalled(existing);
            }

            if (!r.IsInstalled)
            {
                if (existing is { State: not UpdateState.Installing } && OwedReinstalls.KeepMissing(existing, now))
                {
                    ApplyPolicy(existing, o.Policy, OwedReinstalls.KeepPackage(existing, r), now);
                    existing.LastSeenUtc = now;
                    updated++;
                }
                else if (existing is not null && existing.State != UpdateState.Installing)
                {
                    if (existing.AppRestartPending) restartsEnded.Add(key);
                    state.Remove(key);
                    removed++;
                }
                seen.Add(key);
                continue;
            }

            if (!r.UpdateAvailable)
            {
                if (existing is not null)
                {
                    if (existing.State is UpdateState.Installing) { }
                    else if (existing.State == UpdateState.Installed)
                    {
                        existing.LastSeenUtc = now;
                        // The application was started again and Windows registered the staged package: the install is
                        // finished now, and the entry goes the way of every installed one.
                        if (existing.AppRestartPending)
                        {
                            existing.AppRestartPending = false;
                            existing.InstalledVersion = r.InstalledVersion ?? existing.InstalledVersion;
                            restartsEnded.Add(key);
                        }
                    }
                    else
                    {
                        // Updated outside of us (or a previous install finished): show as installed briefly, then purge.
                        existing.State = UpdateState.Installed;
                        existing.InstalledAtUtc ??= now;
                        existing.InstalledVersion = r.InstalledVersion ?? existing.InstalledVersion;
                        existing.LastSeenUtc = now;
                        // What the user asked for is done; it is not a request for the next version.
                        EndRequest(existing);
                        ClearInterruption(existing);
                        resolved++;
                    }
                }
                seen.Add(key);
                continue;
            }

            seen.Add(key);
            if (existing is null)
            {
                var p = CreatePending(o, now);
                state[key] = p;
                newUpdates.Add(p);
                added++;
                continue;
            }

            if (existing.State == UpdateState.Installing) { existing.LastSeenUtc = now; continue; }

            if (existing.State == UpdateState.Installed)
            {
                var installedRecently = existing.InstalledAtUtc is { } t && now - t < PostInstallGrace;
                var sameTarget = string.Equals(existing.AvailableVersion, r.AvailableVersion, StringComparison.OrdinalIgnoreCase);
                // The install found this very version already installed and ran nothing: the scan and the install read
                // the device differently (a leftover registration of an older build next to the current one), and
                // another install would end the same way. Held, without a time limit, until a newer version is offered
                // or the scan stops offering this one. Seen on the owner's device: Firefox "installed" every hour.
                if (existing.NothingToInstall && sameTarget) { existing.LastSeenUtc = now; held.Add(key); continue; }
                // The install staged this very version and Windows registers it when the application next starts (an
                // MSIX package that was running): until then every scan reads the old version, and another install would
                // only stage the same package again - an "install" every hour for as long as Windows Terminal stays open.
                // So it is held like the case above, past the grace period and the retention of installed entries, until
                // the scan shows the new version, a newer one is offered, or AppRestartPendingHold runs out (a safety net
                // for a staged package that never gets registered). Not the post-install grace period: that is two hours.
                if (existing.AppRestartPending && sameTarget && existing.InstalledAtUtc is { } staged && now - staged < AppRestartPendingHold)
                {
                    existing.LastSeenUtc = now;
                    held.Add(key);
                    continue;
                }
                // Installed, and neither winget nor the registry can say which version is there (WingetIncludeUnknown): every scan
                // offers the update again, and another install would end the same way. Held until a newer version is offered, or a
                // scan can read the installed one.
                if (sameTarget && VersionComparer.IsUnknown(r.InstalledVersion) && !existing.AppRestartPending)
                {
                    // Not the version the install was to bring: what the scan reads is what keeps the entry (see the purge below).
                    existing.InstalledVersion = r.InstalledVersion;
                    existing.LastSeenUtc = now;
                    held.Add(key);
                    continue;
                }
                // The grace period covers "installed, but the scan still shows the old version" (pending reboot, stale
                // cache). It does not apply when the install itself already reported a version below the target: that
                // install did not take, so the update is simply still pending - unless a restart is pending, which is
                // exactly when an install reports the old version (a package installed for all users by the service
                // that the user's own registration only picks up at the next sign-in).
                var installKnownIncomplete = !existing.RebootPending && !existing.AppRestartPending
                                             && !VersionComparer.IsUnknown(existing.InstalledVersion) && !string.IsNullOrWhiteSpace(existing.AvailableVersion)
                                             && VersionComparer.Compare(existing.InstalledVersion, existing.AvailableVersion) < 0;
                // Nor does it apply when the install read the new version back from the very source the scan uses and
                // no reboot is pending: a lower version now is a real change on the device (someone reinstalled an
                // older build), so it is a fresh update, not a failure of ours.
                var realChange = existing.InstallVerified && !existing.RebootPending;
                // But a scan that began before the install finished (now is the scan's start) may have read the version
                // before the installer moved it: that reading says nothing about the install and must not undo it. Seen on
                // H-PARALLELSVM: VS Code installed, verified, and installed a second time 51 seconds later.
                var readBeforeInstall = existing.InstalledAtUtc is { } done && done > now;
                if (readBeforeInstall || (installedRecently && sameTarget && !installKnownIncomplete && !realChange)) { existing.LastSeenUtc = now; continue; }
                // install did not stick, or a newer version appeared: start a new cycle but remember failures
                existing.State = UpdateState.Available;
                existing.InstalledAtUtc = null;
                existing.FirstDetectedUtc = now;
                existing.DeferralCount = 0;
                existing.DeferredUntilUtc = null;
                EndRequest(existing);
                existing.LastNotifiedUtc = null;
                existing.Announced = false;
                existing.Dismissed = false;
                // A staged install whose hold ran out did not fail; it is offered once more.
                if (sameTarget && !realChange && !existing.AppRestartPending) existing.FailureCount++;
                if (existing.AppRestartPending) restartsEnded.Add(key);
                existing.InstallVerified = false;
                existing.InstallerBusyUntilUtc = null;
                ClearNetworkHold(existing);
                ClearProcessesInUse(existing);
                existing.UninstallFailedVersion = null;
                ClearMislabeled(existing);
                ClearTechnologyMismatch(existing);
                existing.NothingToInstall = false;
                existing.RebootPending = false;
                existing.AppRestartPending = false;
            }

            // A check that names no version (ApplyPolicy keeps the known one then) is no newer one.
            var versionChanged = !string.IsNullOrWhiteSpace(r.AvailableVersion) && !string.Equals(existing.AvailableVersion, r.AvailableVersion, StringComparison.OrdinalIgnoreCase);
            if (versionChanged)
            {
                // What the last attempts learned belongs to the version they tried: the network is asked again at once, the
                // processes an installer named are no longer waited for (before ApplyPolicy, which merges them into the
                // process names), and an uninstaller that failed gets one attempt with the new package.
                ClearNetworkHold(existing);
                ClearProcessesInUse(existing);
                existing.UninstallFailedVersion = null;
            }
            ApplyPolicy(existing, o.Policy, r, now);
            existing.LastSeenUtc = now;
            if (versionChanged)
            {
                // A newer version is a new thing to tell the user about, even in Quiet mode.
                existing.Announced = false;
                // And a new install: a countdown announced, or a "Close apps and update" given, for the version it
                // replaces is no licence to close anything for this one. The deadline clock keeps running; the user is
                // simply warned (or asked) again when this version's turn comes.
                // Nor is an "Install now" for the version it replaces a request for this one: the update is offered again, and
                // nobody is asked to close an application for a version they did not ask for. What installs by itself (automatic,
                // overdue, still to be installed again) goes on by itself, so an attempt queued for the old version is put back.
                EndRequest(existing);
                ClearInterruption(existing);
                if (existing.State is UpdateState.Scheduled or UpdateState.WaitingForClose) existing.State = UpdateState.Available;
                // A busy Windows Installer or a mislabeled package held back the version it replaces; the new one is tried at once.
                existing.InstallerBusyUntilUtc = null;
                ClearMislabeled(existing);
                ClearTechnologyMismatch(existing);
                // A newer version superseded the one that failed: allow automatic retries again, whatever state the failures
                // left the update in (one tried again by now is Available or Deferred, with its count).
                existing.FailureCount = 0;
                existing.FailedAtUtc = null;
                if (existing.State == UpdateState.Failed) { existing.State = UpdateState.Available; existing.LastError = null; }
            }
            // The installed version's uninstaller fails (PreviousUninstallFailed): every automatic retry would fail alike, so
            // only the user's own Update tries again while that version is installed.
            else if (existing.State == UpdateState.Failed && existing.FailureCount < MaxAutomaticRetries && IsAutomaticRetryDue(existing, now)
                     && !existing.NeedsManualUninstall())
            {
                existing.State = UpdateState.Available; // retry on the next opportunity
            }
            updated++;
        }

        // Tracked updates whose combination was checked but no longer reported at all -> resolved (e.g. policy removed the app)
        foreach (var key in state.Keys.ToList())
        {
            if (seen.Contains(key) || !checkedKeys.Contains(key)) continue;
            var u = state[key];
            if (u.State == UpdateState.Installing) continue;
            if (u.AppRestartPending) restartsEnded.Add(key);
            state.Remove(key);
            removed++;
        }

        // Applications to be installed again that this scan did not answer for (their user signed out, another copy in the
        // other context, winget failed): retried like the ones it did, and forgotten after the same time.
        foreach (var key in state.Keys.ToList())
        {
            var u = state[key];
            if (u.ReinstallOwed is null || u.State == UpdateState.Installing || answered.Contains(key) || OwedReinstalls.KeepMissing(u, now)) continue;
            state.Remove(key);
            removed++;
        }

        // Purge old "Installed" entries - but not one this scan is held back by: without it the update would be new again.
        // Nor one that would hold a scan back which this time did not look, or failed to (the user signed out, winget timed
        // out): only an answer ends NothingToInstall or a version nobody can read, and only an answer or its time limit a wait for the application's restart.
        foreach (var key in state.Keys.ToList())
        {
            var u = state[key];
            if (u.State != UpdateState.Installed || u.InstalledAtUtc is not { } t || now - t <= InstalledRetention || held.Contains(key)) continue;
            if (!answered.Contains(key) && (u.NothingToInstall || VersionComparer.IsUnknown(u.InstalledVersion) || (u.AppRestartPending && now - t < AppRestartPendingHold))) continue;
            if (u.AppRestartPending) restartsEnded.Add(key);
            state.Remove(key);
        }

        return new MergeSummary(added, updated, resolved, removed, newUpdates, restartsEnded, finished);
    }

    /// <summary>
    /// Ends what the user asked for this version of the update: "Install now", its place in the queue, and any licence to
    /// close applications. Everything of the kind belongs to one update cycle (<see cref="Merge"/>).
    /// </summary>
    private static void EndRequest(PendingUpdate u)
    {
        u.InstallRequested = false;
        u.PrioritizedUtc = null;
        u.ForceCloseAtUtc = null;
        u.ForceCloseRequestedUtc = null;
    }

    /// <summary>
    /// Whether a scan shows that the interrupted install of <paramref name="u"/> did its work: the installed version is above
    /// the one before it, or, where that was not known, at least the one it was to bring.
    /// </summary>
    private static bool InterruptedInstallFinished(PendingUpdate u, UpdateCheckResult r) =>
        r.Error is null && r.IsInstalled && !VersionComparer.IsUnknown(r.InstalledVersion)
        && (VersionComparer.IsUnknown(u.InstalledVersion)
            ? !VersionComparer.IsUnknown(u.AvailableVersion) && VersionComparer.Compare(r.InstalledVersion, u.AvailableVersion) >= 0
            : VersionComparer.Compare(r.InstalledVersion, u.InstalledVersion) > 0);

    /// <summary>
    /// Whether a scan at <paramref name="now"/> may turn a failed update back into an available one: at least
    /// <see cref="AutomaticRetryInterval"/> after the failure. A failure without a time (a state file of an older agent)
    /// is retried as before.
    /// </summary>
    public static bool IsAutomaticRetryDue(PendingUpdate u, DateTimeOffset now) =>
        u.FailedAtUtc is not { } failed || now - failed >= AutomaticRetryInterval;

    /// <summary>
    /// Drops the tracked updates of applications that are no longer among the enabled ones: removed from the
    /// configuration, disabled, or rejected by the configuration reader (a "web" application without its URLs).
    /// <see cref="Merge"/> cannot do this: such an application is never checked, so it is neither reported nor among
    /// the checked keys, and its update would survive every scan. One that was already scheduled then sits at
    /// "Preparing updates" for good, because the install flow finds no policy and has nothing to run. An install in
    /// flight is left alone. Returns how many entries were dropped.
    /// </summary>
    public static int PruneUnconfigured(IDictionary<string, PendingUpdate> state, IEnumerable<AppPolicy> enabledApps)
    {
        var configured = enabledApps.Select(a => a.AppId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = 0;
        foreach (var key in state.Keys.ToList())
        {
            var u = state[key];
            if (u.State == UpdateState.Installing || configured.Contains(u.AppId)) continue;
            state.Remove(key);
            removed++;
        }
        return removed;
    }

    /// <summary>
    /// Corrects the tracked updates of <paramref name="appId"/> that were written with a provisioned MSIX bundle's version
    /// as the installed one: the service's own check read SYSTEM's winget listing, which shows the bundle's version, and
    /// the take-over of 1.1.56 recorded it too (PowerShell 7.7 on CPC-hsk-HSNE00X: installed 2026.1110.418.0 for package
    /// 7.7.0.0). Only an installed version that is exactly <paramref name="bundleVersion"/> (ordinal) is replaced, by
    /// <paramref name="packageVersion"/>, so a second call changes nothing. An install in flight is left alone. Returns
    /// the keys of the corrected entries; the caller saves the state.
    /// </summary>
    public static IReadOnlyList<string> CorrectMsixBundleVersions(IDictionary<string, PendingUpdate> state, string appId, string bundleVersion, string packageVersion)
    {
        if (string.IsNullOrWhiteSpace(bundleVersion) || string.IsNullOrWhiteSpace(packageVersion)
            || string.Equals(bundleVersion, packageVersion, StringComparison.Ordinal)) return [];
        var corrected = new List<string>();
        foreach (var (key, u) in state)
        {
            if (u.State == UpdateState.Installing || !string.Equals(u.AppId, appId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(u.InstalledVersion, bundleVersion, StringComparison.Ordinal)) continue;
            u.InstalledVersion = packageVersion;
            corrected.Add(key);
        }
        return corrected;
    }

    private static PendingUpdate CreatePending(ScanOutcome o, DateTimeOffset now)
    {
        var p = new PendingUpdate
        {
            AppId = o.Policy.AppId,
            Context = o.Context,
            UserSid = o.Context == InstallContext.User ? o.UserSid : null,
            Source = o.Result.Source,
            State = UpdateState.Available,
            FirstDetectedUtc = now,
            LastSeenUtc = now,
        };
        ApplyPolicy(p, o.Policy, o.Result, now);
        return p;
    }

    /// <summary>Copies policy-derived and result-derived fields; safe to re-apply when the policy changes.</summary>
    public static void ApplyPolicy(PendingUpdate p, AppPolicy policy, UpdateCheckResult r, DateTimeOffset now)
    {
        p.DisplayName = string.IsNullOrWhiteSpace(policy.DisplayName) ? policy.AppId : policy.DisplayName;
        p.InstalledVersion = r.InstalledVersion ?? p.InstalledVersion;
        p.AvailableVersion = r.AvailableVersion ?? p.AvailableVersion;
        p.Source = r.Source;
        p.Mandatory = policy.Mandatory;
        p.MaxDeferrals = policy.MaxDeferrals;
        p.AutoInstall = policy.AutoInstall;
        p.ForceCloseAtDeadline = policy.ForceCloseAtDeadline;
        p.CloseGracePeriodMinutes = policy.CloseGracePeriodMinutes;
        p.DeferralOptionsMinutes = [.. policy.DeferralOptionsMinutes];
        // The configured processes, and the executables an installer refused to run beside (path entries, see ProcessSelector).
        p.ProcessNames = [.. policy.ProcessNames, .. p.InUseProcessPaths.Where(e => !policy.ProcessNames.Contains(e, StringComparer.OrdinalIgnoreCase))];
        p.DeadlineUtc = policy.Mandatory && policy.DeadlineHours > 0 ? p.FirstDetectedUtc.AddHours(policy.DeadlineHours) : null;
        p.WingetId = r.WingetId ?? policy.WingetId;
        p.WingetIdAlternatives = policy.WingetId;
        p.WingetSourceName = policy.WingetSourceName;
        p.WingetExtraArgs = policy.WingetExtraArgs;
        p.WingetReplaceOnMismatch = policy.WingetReplaceOnMismatch;
        p.WingetUncorrelated = r.WingetUncorrelated;
        p.DownloadUrl = r.DownloadUrl;
        p.InstallerArgs = r.InstallerArgs;
        p.InstallerType = r.InstallerType;
        p.Sha256 = r.Sha256;
        // A scan that found no icon (the entry briefly missing mid-upgrade, an older tray) keeps the one already known.
        p.IconPath = r.IconPath ?? p.IconPath;
        if (p.DeferredUntilUtc is { } d && p.DeadlineUtc is { } dl && d > dl) p.DeferredUntilUtc = dl;
    }

    /// <summary>
    /// Decides what to do for one tracked update on this tick. <paramref name="mode"/> only changes how often the user is
    /// interrupted, never whether an update is installed or enforced; it defaults to <see cref="NotificationMode.Reminders"/>
    /// so that callers which do not care about notification volume keep the original cadence.
    /// </summary>
    public static PolicyAction Decide(PendingUpdate u, DateTimeOffset now, TimeSpan notificationInterval, bool blockingProcessesRunning,
        NotificationMode mode = NotificationMode.Reminders)
    {
        var action = DecideCore(u, now, notificationInterval, blockingProcessesRunning, mode);
        // The last installer refused to run while processes used its files and none of them is in sight now: the automatic
        // install waits (scripted tools come and go); while they run, the close prompt for them goes ahead as usual.
        // Once the user was asked to close them (WaitingForClose) and has, the install goes ahead at once.
        if (action.Kind == PolicyActionKind.Install && u.IsHeldForProcessesInUse(now) && u.State != UpdateState.WaitingForClose) return PolicyAction.None;
        // The last attempt found Windows Installer busy with someone else's installation: nothing that leads to an install
        // - the install itself, a close prompt, a forced close - until the retry time. Notifications go on as usual, and a
        // mandatory update past its deadline keeps its deadline: it simply cannot install before Windows Installer is free.
        // The same for a winget package that was found mislabeled: the installer would only reinstall the installed version.
        // And for a version winget refuses for its installer type while the take-over is off: until a newer version, the
        // take-over or the user's own "Update", every attempt would be refused alike.
        // And after an install whose tray agent went away: it may have finished, which the next scan shows.
        return action.Kind is PolicyActionKind.Install or PolicyActionKind.ForceClose or PolicyActionKind.PromptClose
               && (u.IsHeldForInstaller(now) || u.IsHeldForNetwork(now) || u.IsHeldAsMislabeled(now) || u.IsHeldAsTechnologyMismatch() || u.IsHeldAsInterrupted(now))
            ? PolicyAction.None
            : action;
    }

    private static PolicyAction DecideCore(PendingUpdate u, DateTimeOffset now, TimeSpan notificationInterval, bool blockingProcessesRunning,
        NotificationMode mode)
    {
        switch (u.State)
        {
            case UpdateState.Installing:
            case UpdateState.Installed:
                return PolicyAction.None;
            case UpdateState.Scheduled:
                return new PolicyAction(PolicyActionKind.Install);
        }

        var quiet = mode == NotificationMode.Quiet;
        var notificationDue = u.LastNotifiedUtc is null || now - u.LastNotifiedUtc.Value >= notificationInterval;

        // A failed install is not retried automatically until the next scan re-evaluates it (see Merge); the user can
        // still choose "Install now". Reminders repeat the failure at the notification cadence; Quiet reports each
        // failure once (MarkFailed clears LastNotifiedUtc, so a new failure is announced again).
        if (u.State == UpdateState.Failed)
        {
            var failureDue = quiet ? u.LastNotifiedUtc is null : notificationDue;
            return failureDue ? new PolicyAction(PolicyActionKind.Notify, NotificationKind.Failed) : PolicyAction.None;
        }

        if (u.IsPastDeadline(now))
        {
            if (!blockingProcessesRunning) return new PolicyAction(PolicyActionKind.Install);

            // First time we see blocking processes after the deadline: prompt and start the grace-period countdown.
            if (u.ForceCloseAtUtc is null && u.ForceCloseAtDeadline) return new PolicyAction(PolicyActionKind.PromptClose, NotificationKind.CloseApplications);
            if (u.ForceCloseAtDeadline && u.ForceCloseAtUtc is { } f && now >= f) return new PolicyAction(PolicyActionKind.ForceClose);
            // Grace period running, or forced close disabled: keep reminding at the notification cadence
            return notificationDue ? new PolicyAction(PolicyActionKind.PromptClose, NotificationKind.CloseApplications) : PolicyAction.None;
        }

        if (u.IsDeferred(now)) return PolicyAction.None;

        // An application the take-over removed is installed again whatever its policy says: the user is without it.
        var automatic = u.AutoInstall || u.InstallRequested || u.ReinstallOwed is not null;
        if (automatic && !blockingProcessesRunning) return new PolicyAction(PolicyActionKind.Install);

        // Both of these need the user to act, so Quiet mode keeps them at the normal cadence.
        if (blockingProcessesRunning && (automatic || u.Mandatory || u.State == UpdateState.WaitingForClose))
            return notificationDue ? new PolicyAction(PolicyActionKind.PromptClose, NotificationKind.CloseApplications) : PolicyAction.None;

        if (u.Mandatory && u.DeadlineUtc is { } dl && dl - now <= DeadlineWarningWindow)
            return notificationDue ? new PolicyAction(PolicyActionKind.Notify, NotificationKind.DeadlineApproaching) : PolicyAction.None;

        // Quiet mode announces an update once. Everything that moved LastNotifiedUtc afterwards (a deferral running out,
        // a dismissal) must not produce a second toast; only the cases above may interrupt again.
        if (quiet && u.Announced) return PolicyAction.None;

        return notificationDue ? new PolicyAction(PolicyActionKind.Notify, NotificationKind.UpdateAvailable) : PolicyAction.None;
    }

    /// <summary>
    /// How long a user's "Close apps and update" stays a licence for the service to kill. The install normally starts
    /// within seconds; the window only guards against a request that was persisted and then sat around (no tray agent
    /// for a user-context install, a service restart), after which the user is asked again rather than surprised.
    /// </summary>
    public static readonly TimeSpan ForceCloseRequestWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// Decides whether the service may terminate the processes that block an update itself instead of prompting the
    /// user again. Two things earn that, and nothing else: the user pressed "Close apps and update" recently - the
    /// dialog warns that unsaved work may be lost, and the tray has already closed everything it could reach in its
    /// own session - or deadline enforcement is on and its grace period has run out. Without this the service keeps
    /// re-prompting for processes no tray agent can ever close (elevated, or in another session) and the dialog
    /// reappears forever. The user's click covers only what ran when it was given (<see cref="CloseRequestCovers"/>);
    /// deadline enforcement, announced with its time, covers all of <paramref name="blocking"/>.
    /// </summary>
    public static bool MayServiceForceClose(PendingUpdate u, DateTimeOffset now, IReadOnlyCollection<BlockingProcessInfo> blocking)
    {
        if (u.State is UpdateState.Installing or UpdateState.Installed) return false;
        if (CloseRequestCovers(u, now, blocking)) return true;
        // Both licences must belong to this update cycle: a timestamp from before it was detected (a state file written
        // by an older agent that carried it over to a newer version) was given for something else.
        return u.ForceCloseAtDeadline && u.IsPastDeadline(now) && u.ForceCloseAtUtc is { } at && at >= u.FirstDetectedUtc && now >= at;
    }

    /// <summary>
    /// True while a "Close apps and update" from this update cycle is less than <see cref="ForceCloseRequestWindow"/> old.
    /// One from the future does not count: the clock was set back since, and process start times say nothing about which
    /// came first any more.
    /// </summary>
    public static bool HasForceCloseRequest(PendingUpdate u, DateTimeOffset now) =>
        u.ForceCloseRequestedUtc is { } requested && requested >= u.FirstDetectedUtc && requested <= now && now - requested <= ForceCloseRequestWindow;

    /// <summary>
    /// Whether the user's "Close apps and update" is in force and covers every one of <paramref name="blocking"/>
    /// (<see cref="CloseRequestScope"/>). An application the user opened again after the click, while other installs or a
    /// busy Windows Installer held this one up, is not covered: closing it would lose work nobody agreed to lose.
    /// </summary>
    public static bool CloseRequestCovers(PendingUpdate u, DateTimeOffset now, IReadOnlyCollection<BlockingProcessInfo> blocking) =>
        u.ForceCloseRequestedUtc is { } requested && HasForceCloseRequest(u, now) && CloseRequestScope.NotCovered(blocking, requested).Count == 0;

    /// <summary>
    /// Whether the "Close apps and update" in force already is the user's answer to being asked again
    /// (<see cref="PendingUpdate.CloseAskedAgainUtc"/>). When it too is overtaken by newer processes, something starts them
    /// again by itself (or the user keeps using the application): asking once more would go on forever. The earlier
    /// question counts only within this update cycle, after its last failure and for <see cref="ForceCloseRequestWindow"/>.
    /// Never for an update whose deadline enforces the close: its countdown ends the asking.
    /// </summary>
    public static bool IsCloseRequestOvertakenAgain(PendingUpdate u, DateTimeOffset now) =>
        HasForceCloseRequest(u, now)
        && u.CloseAskedAgainUtc is { } asked && asked <= u.ForceCloseRequestedUtc
        && asked >= u.FirstDetectedUtc && (u.FailedAtUtc is not { } failed || asked > failed) && now - asked <= ForceCloseRequestWindow
        && !(u.ForceCloseAtDeadline && u.IsPastDeadline(now));

    /// <summary>
    /// Forgets a forced-close time or a "Close apps and update" that predates the current update cycle, the way
    /// <see cref="Merge"/> clears both when a cycle starts. Older agents did not clear them when a newer version
    /// superseded a pending one, so a state file can still carry them. With <paramref name="now"/> also a "Close apps and
    /// update" from the future (<see cref="HasForceCloseRequest"/>): once the clock that was set back has caught up with it,
    /// an application opened in between would look as if it had been running at the click. Returns true when something was
    /// cleared.
    /// </summary>
    public static bool ClearStaleForceClose(PendingUpdate u, DateTimeOffset? now = null)
    {
        var cleared = false;
        if (u.ForceCloseAtUtc is { } at && at < u.FirstDetectedUtc) { u.ForceCloseAtUtc = null; cleared = true; }
        if (u.ForceCloseRequestedUtc is { } requested && (requested < u.FirstDetectedUtc || requested > now)) { u.ForceCloseRequestedUtc = null; cleared = true; }
        return cleared;
    }

    /// <summary>
    /// Forgets a countdown to a forced close that the service was not awake for from its announcement on
    /// (<see cref="PendingUpdate.ForceCloseSinceUtc"/> before <paramref name="awakeSince"/>, see <see cref="ServiceHeartbeat"/>;
    /// or no such time, from an older agent). The device slept, or the service was gone: the user may have had none of the
    /// time they were promised, and is told, and given the whole grace period, again. That is on purpose without a limit: a
    /// device never awake for one whole grace period is asked every time and never loses an application by force; the
    /// update still installs as soon as the application is closed. Returns true when something was cleared. Pure.
    /// </summary>
    public static bool ClearLostCountdown(PendingUpdate u, DateTimeOffset awakeSince)
    {
        if (u.ForceCloseAtUtc is null || u.ForceCloseSinceUtc >= awakeSince) return false;
        u.ForceCloseAtUtc = null;
        return true;
    }

    /// <summary>
    /// The prompt that was to announce the countdown begun at <paramref name="announcedAt"/> reached nobody: it does not run.
    /// The next prompt begins one. An earlier countdown, announced before, is left alone.
    /// </summary>
    public static void WithdrawUnannouncedCountdown(PendingUpdate u, DateTimeOffset announcedAt)
    {
        if (u.ForceCloseSinceUtc == announcedAt) u.ForceCloseAtUtc = null;
    }

    /// <summary>
    /// Whether an update would really start installing at its turn: it is installing already, nothing of it is
    /// running (<paramref name="blocking"/> is empty), or the service may close what is (see
    /// <see cref="MayServiceForceClose"/>). An update that would only ask the user to close something is not ready, and
    /// does not hold anyone else up.
    /// </summary>
    public static bool IsReadyToInstall(PendingUpdate u, DateTimeOffset now, IReadOnlyCollection<BlockingProcessInfo> blocking) =>
        u.State == UpdateState.Installing || blocking.Count == 0 || MayServiceForceClose(u, now, blocking);

    /// <summary>
    /// What an update does when its turn comes: it holds the install lock, so nothing else is installing, and this
    /// is the moment right before its installer would start. That is the only place the user is asked to close an
    /// application and the only place anything is closed for them, so a closed application is never left waiting
    /// behind other installs. <paramref name="anotherInstallReady"/> is whether another queued install would start
    /// as soon as this one lets go; a blocked update then gives up its turn instead of asking - it stays queued, and
    /// the prompt comes once nothing is left ahead of it. <paramref name="blocking"/> is what runs right now: a "Close
    /// apps and update" that does not cover all of it closes nothing, and the user is asked again - once
    /// (<see cref="IsCloseRequestOvertakenAgain"/>).
    /// </summary>
    public static TurnAction DecideAtTurn(PendingUpdate u, DateTimeOffset now, IReadOnlyCollection<BlockingProcessInfo> blocking, bool anotherInstallReady)
    {
        if (blocking.Count == 0) return TurnAction.Install;
        if (MayServiceForceClose(u, now, blocking)) return TurnAction.CloseAndInstall;
        if (IsCloseRequestOvertakenAgain(u, now)) return TurnAction.StartedAgain;
        return anotherInstallReady ? TurnAction.Yield : TurnAction.PromptClose;
    }

    // ---------------------------------------------------------------- per-user updates and their user

    /// <summary>
    /// Where the processes of <paramref name="u"/> are looked for (and closed): for a machine-wide update in every
    /// interactive session (<paramref name="sessionId"/> null), for a per-user one only in its own user's session,
    /// <paramref name="userSessionId"/>, the one that user's tray agent is connected from. False for a per-user update
    /// without a connected agent: there is no session to look in, and never "every session" instead. Such an update can
    /// neither be asked about nor installed, so it stays tracked, untouched, until the agent is back. Pure.
    /// </summary>
    public static bool TryGetProcessScope(PendingUpdate u, int? userSessionId, out int? sessionId)
    {
        sessionId = u.Context == InstallContext.User ? userSessionId : null;
        return u.Context != InstallContext.User || userSessionId is not null;
    }

    /// <summary>
    /// The policy tick met a per-user update whose user has no tray agent: a forced-close time that passed meanwhile is
    /// forgotten, so the returning user is asked, and given the grace period, again instead of losing the application at
    /// once. A countdown still running is kept (an agent that only restarts). Returns true when something was cleared.
    /// </summary>
    public static bool ClearForceCloseWhileAway(PendingUpdate u, DateTimeOffset now)
    {
        if (u.Context != InstallContext.User || u.ForceCloseAtUtc is not { } at || now < at) return false;
        u.ForceCloseAtUtc = null;
        return true;
    }

    /// <summary>
    /// The install turn of a per-user update came (or was under way) while its user has no tray agent. Not a failure: the
    /// update stays queued, or as it was, and goes on when the agent is back; a countdown to a forced close does not.
    /// </summary>
    public static void MarkUserAway(PendingUpdate u)
    {
        if (u.State == UpdateState.Installing) u.State = UpdateState.Scheduled;
        u.ForceCloseAtUtc = null;
        ClearInstallProgress(u);
    }

    // ---------------------------------------------------------------- downloading ahead of the close prompt

    /// <summary>
    /// How long an installer downloaded ahead (<see cref="PendingUpdate.PrefetchedInstallerPath"/>) is relied on: a deferral
    /// can last days, and winget's own temp clean-up may take the file meanwhile. Older, it is deleted and downloaded again
    /// at the next turn that needs it.
    /// </summary>
    public static readonly TimeSpan PrefetchMaxAge = TimeSpan.FromDays(7);

    /// <summary>
    /// Whether the update carries an installer downloaded ahead for the version it offers now, young enough to rely on. Pure:
    /// that the file is still there is the caller's check.
    /// </summary>
    public static bool HasUsablePrefetch(PendingUpdate u, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(u.PrefetchedInstallerPath)
        && !string.IsNullOrWhiteSpace(u.AvailableVersion)
        && string.Equals(u.PrefetchedVersion, u.AvailableVersion, StringComparison.OrdinalIgnoreCase)
        && u.PrefetchedAtUtc is { } at && now - at < PrefetchMaxAge && now >= at - TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether the installer of <paramref name="u"/> may be downloaded ahead of its install at all: a winget update (the web
    /// provider downloads inside its install), a version that names a download, not given up on for this version
    /// (<see cref="PendingUpdate.PrefetchSkippedVersion"/>). Pure.
    /// </summary>
    public static bool MayPrefetch(PendingUpdate u) =>
        u.Source == UpdateSource.Winget
        && u.ReinstallOwed is null
        && Providers.WingetPrefetch.IsNameableVersion(u.AvailableVersion)
        && !string.Equals(u.PrefetchSkippedVersion, u.AvailableVersion, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the install turn downloads the installer before it asks the user to close (or closes) the application: only
    /// when an application of the update is running and the turn would ask (<see cref="TurnAction.PromptClose"/>) or close
    /// (<see cref="TurnAction.CloseAndInstall"/>) - never for a turn that installs at once or yields to the installs ahead
    /// (those go first, and the download comes when this update's prompt would) - and when the update may be downloaded
    /// ahead and has no usable download yet (<paramref name="prefetchReady"/>: <see cref="HasUsablePrefetch"/> and the file
    /// is there). Pure.
    /// </summary>
    public static bool ShouldPrefetchAtTurn(PendingUpdate u, TurnAction action, bool blockingProcessesRunning, bool prefetchReady) =>
        blockingProcessesRunning && action is TurnAction.PromptClose or TurnAction.CloseAndInstall && !prefetchReady && MayPrefetch(u);

    /// <summary>
    /// The policy tick's close prompt for an update whose installer is not yet on disk goes to the install turn instead,
    /// which downloads it first and asks then (<see cref="ShouldPrefetchAtTurn"/>). Pure.
    /// </summary>
    public static bool RoutesPromptToTurn(PolicyAction action, PendingUpdate u, bool prefetchReady) =>
        action.Kind == PolicyActionKind.PromptClose && !prefetchReady && MayPrefetch(u);

    /// <summary>
    /// Whether the update installs by itself once nothing blocks it: queued (<see cref="UpdateState.Scheduled"/>), past its
    /// deadline, or set to install automatically or asked for by the user - and not deferred. A close prompt the tick sent to
    /// the turn (<see cref="RoutesPromptToTurn"/>) may belong to an update that is none of these (a mandatory update before
    /// its deadline only invites the user): when its application is closed by the time the turn comes, the turn does not
    /// install it, exactly as the tick would not have. Pure.
    /// </summary>
    public static bool InstallsWhenUnblocked(PendingUpdate u, DateTimeOffset now) =>
        u.State == UpdateState.Scheduled || u.IsPastDeadline(now) || (!u.IsDeferred(now) && (u.AutoInstall || u.InstallRequested || u.ReinstallOwed is not null));

    /// <summary>The installer of the offered version is on disk at <paramref name="path"/>.</summary>
    public static void MarkPrefetched(PendingUpdate u, string version, string path, DateTimeOffset now)
    {
        u.PrefetchedVersion = version;
        u.PrefetchedInstallerPath = path;
        u.PrefetchedAtUtc = now;
        u.PrefetchingSinceUtc = null;
    }

    /// <summary>Downloading ahead failed or does not apply for <paramref name="version"/>: it is not tried again for it.</summary>
    public static void MarkPrefetchSkipped(PendingUpdate u, string? version)
    {
        u.PrefetchSkippedVersion = version;
        u.PrefetchingSinceUtc = null;
    }

    /// <summary>Forgets an installer downloaded ahead (the caller deletes the file, if it is still there).</summary>
    public static void ClearPrefetch(PendingUpdate u)
    {
        u.PrefetchedVersion = null;
        u.PrefetchedInstallerPath = null;
        u.PrefetchedAtUtc = null;
    }

    /// <summary>
    /// The installers downloaded ahead that are no longer wanted after a change to the tracked updates (a scan's merge, a
    /// removal): of <paramref name="before"/> (key and path), those whose update is gone, carries another path now, is
    /// installed, or no longer has a usable download (<see cref="HasUsablePrefetch"/>: a newer version superseded it, or it
    /// grew too old). Pure; the caller deletes the files and clears the fields.
    /// </summary>
    public static IReadOnlyList<(string Key, string Path)> StalePrefetches(IEnumerable<(string Key, string Path)> before,
        IReadOnlyDictionary<string, PendingUpdate> state, DateTimeOffset now)
    {
        var stale = new List<(string, string)>();
        foreach (var (key, path) in before)
        {
            if (!state.TryGetValue(key, out var u)
                || !string.Equals(u.PrefetchedInstallerPath, path, StringComparison.OrdinalIgnoreCase)
                || u.State == UpdateState.Installed
                || !HasUsablePrefetch(u, now))
                stale.Add((key, path));
        }
        return stale;
    }

    /// <summary>
    /// The policy tick's close prompt, held back while an install is running or ready to start
    /// (<paramref name="installAhead"/>): the user would close the application and then wait for the others, and
    /// might well reopen it. The prompt comes on a later tick, once nothing is ahead of this update any more.
    /// </summary>
    public static PolicyAction HoldPromptForTurn(PolicyAction action, bool installAhead) =>
        action.Kind == PolicyActionKind.PromptClose && installAhead ? PolicyAction.None : action;

    /// <summary>
    /// Records that a user pressed "Close apps and update" for this update: at <paramref name="clickedUtc"/> as the tray
    /// agent reports it, or at <paramref name="now"/> when it does not say. A reported time can only narrow what the click
    /// covers, never extend it: one later than now counts as now.
    /// </summary>
    public static void RequestForcedClose(PendingUpdate u, DateTimeOffset now, DateTimeOffset? clickedUtc = null)
    {
        if (u.State is UpdateState.Installed) return;
        u.ForceCloseRequestedUtc = clickedUtc is { } clicked && clicked < now ? clicked : now;
    }

    /// <summary>Applies a user deferral. Returns false (and leaves the update untouched) when the request is not allowed.</summary>
    public static bool TryDefer(PendingUpdate u, int minutes, DateTimeOffset now, out string? reason)
    {
        reason = null;
        if (!u.CanDefer(now))
        {
            reason = u.IsPastDeadline(now) ? "The deadline has passed."
                : u.IsDeferred(now) ? $"Already deferred until {u.DeferredUntilUtc!.Value.ToLocalTime():t}."
                : "No more deferrals are allowed.";
            return false;
        }
        if (minutes <= 0 || (u.DeferralOptionsMinutes.Count > 0 && !u.DeferralOptionsMinutes.Contains(minutes)))
        { reason = "That deferral length is not allowed."; return false; }

        var until = now.AddMinutes(minutes);
        if (u.DeadlineUtc is { } dl && until > dl) until = dl;
        u.DeferredUntilUtc = until;
        u.DeferralCount++;
        u.State = UpdateState.Deferred;
        u.ForceCloseAtUtc = null;
        u.ForceCloseRequestedUtc = null; // the user changed their mind; withdraw the licence to kill
        u.LastNotifiedUtc = now;
        u.Dismissed = false;
        u.InstallRequested = false;
        u.PrioritizedUtc = null;
        return true;
    }

    public static void Dismiss(PendingUpdate u, DateTimeOffset now)
    {
        if (u.State is UpdateState.Installing or UpdateState.Installed or UpdateState.Scheduled) return;
        u.Dismissed = true;
        u.InstallRequested = false;
        u.PrioritizedUtc = null;
        u.ForceCloseRequestedUtc = null; // the user changed their mind; withdraw the licence to kill
        u.LastNotifiedUtc = now;
        if (u.State is UpdateState.WaitingForClose or UpdateState.Deferred) u.State = UpdateState.Available;
        if (!u.IsPastDeadline(now)) u.ForceCloseAtUtc = null;
    }

    /// <param name="prioritizedUtc">
    /// Set when the user picked this update on its own: it goes before the other queued installs. A second pick keeps
    /// the first one's time, so two picked updates keep the order they were picked in.
    /// </param>
    public static void RequestInstall(PendingUpdate u, DateTimeOffset? prioritizedUtc = null)
    {
        if (u.State is UpdateState.Installing or UpdateState.Installed) return;
        u.State = UpdateState.Scheduled;
        u.InstallRequested = true;
        if (prioritizedUtc is not null) u.PrioritizedUtc ??= prioritizedUtc;
        u.DeferredUntilUtc = null;
        u.Dismissed = false;
        // "Install now" tries at once; the install turn still waits for a busy Windows Installer before it starts anything,
        // and checks winget's package again.
        u.InstallerBusyUntilUtc = null;
        u.MislabeledUntilUtc = null;
        // So does a wait for the network or for an installer's processes; the turn still asks to close those that run.
        u.NetworkRetryUtc = null;
        u.InUseRetryUtc = null;
        // And for the check after an interrupted install: the installer itself finds out what is there.
        EndInterruptedHold(u);
        // A version winget refused for its installer type is tried again when the user asks: it may simply be refused again.
        ClearTechnologyMismatch(u);
    }

    /// <summary>
    /// The installer is about to start: <paramref name="startedUtc"/> times the install (for the history and the expected
    /// duration), the phase starts at <see cref="InstallPhase.Starting"/> and the download counts are cleared.
    /// </summary>
    /// <param name="requestId">For a per-user update, the request its tray agent is about to get (<see cref="PendingUpdate.UserInstallRequestId"/>).</param>
    public static void MarkInstalling(PendingUpdate u, DateTimeOffset? startedUtc = null, int? expectedInstallSeconds = null, string? requestId = null)
    {
        u.UserInstallRequestId = requestId;
        u.InterruptedAtUtc = null;
        u.State = UpdateState.Installing;
        u.LastError = null;
        u.InstallStartedUtc = startedUtc;
        u.InstallPhase = InstallPhase.Starting;
        u.DownloadedBytes = null;
        u.DownloadTotalBytes = null;
        u.WaitingForInstallerSinceUtc = null;
        u.InstallerBusyUntilUtc = null;
        // The counts of refusals in a row and the learned processes stay: they belong to the version, not to one attempt.
        u.NetworkRetryUtc = null;
        u.InUseRetryUtc = null;
        ClearMislabeled(u);
        u.TechnologyMismatchVersion = null;
        if (expectedInstallSeconds is not null) u.ExpectedInstallSeconds = expectedInstallSeconds;
    }

    /// <summary>
    /// Forgets the progress of an install that has ended (or never started): phase, download counts, start time and a
    /// wait for Windows Installer. Called after the history entry was taken, which reads the start time.
    /// </summary>
    public static void ClearInstallProgress(PendingUpdate u)
    {
        u.InstallStartedUtc = null;
        u.InstallPhase = null;
        u.DownloadedBytes = null;
        u.DownloadTotalBytes = null;
        u.WaitingForInstallerSinceUtc = null;
        // A download ahead of the close prompt that a service stop interrupted is not running either (state load clears it here).
        u.PrefetchingSinceUtc = null;
    }

    /// <summary>
    /// The attempt ended without a result (an exception, the service stopping): an update still marked as installing is
    /// available again, as after a restart of the service. A running countdown belonged to that attempt; what the user
    /// asked for stays. Returns false, changing nothing, for an update in any other state.
    /// With <paramref name="now"/>, an install that a tray agent was asked for is interrupted instead
    /// (<see cref="MarkInterrupted"/>): it goes on in the user's session without the service.
    /// </summary>
    public static bool ReleaseInterrupted(PendingUpdate u, DateTimeOffset? now = null)
    {
        if (u.State != UpdateState.Installing) return false;
        if (now is { } at && u is { Context: InstallContext.User, UserInstallRequestId: not null })
        {
            MarkInterrupted(u, "The service stopped during the install.", at);
            return true;
        }
        u.State = UpdateState.Available;
        u.ForceCloseAtUtc = null;
        ClearInstallProgress(u);
        return true;
    }

    /// <summary>
    /// How many installs in a row may be interrupted (<see cref="MarkInterrupted"/>) before the next one counts as a failure.
    /// A user signs out in the middle of an install now and then; an install that takes its own tray agent down every time
    /// would otherwise be repeated for good without a word anywhere.
    /// </summary>
    public const int MaxInterruptions = 3;

    /// <summary>Whether an install whose tray agent went away is to be held (<see cref="MarkInterrupted"/>) or counted as a failure. Pure.</summary>
    public static bool HoldsForInterruption(PendingUpdate u) => u.Interruptions < MaxInterruptions;

    /// <summary>
    /// The tray agent went away during the install it was asked for (sign-out, crash, a lost connection), or never got to
    /// hear of it. The install may have finished all the same, so this is not a failure: no
    /// <see cref="PendingUpdate.FailureCount"/>, history entry, event or toast. The update goes back to Available with
    /// <paramref name="message"/> as its reason, and nothing is installed, asked or closed for it (see <see cref="Decide"/>)
    /// before a scan begun afterwards has looked (<see cref="Merge"/>), or the agent has delivered the result after all.
    /// The user's request stays. A countdown does not.
    /// </summary>
    public static void MarkInterrupted(PendingUpdate u, string message, DateTimeOffset now)
    {
        if (u.State is UpdateState.Installing or UpdateState.Scheduled) u.State = UpdateState.Available;
        u.InterruptedAtUtc = now;
        u.Interruptions++;
        u.LastError = message;
        u.ForceCloseAtUtc = null;
        ClearInstallProgress(u);
    }

    /// <summary>The interrupted install was looked for, or the user asks for a new one: the wait and its reason end. The count stays.</summary>
    private static void EndInterruptedHold(PendingUpdate u)
    {
        if (u.InterruptedAtUtc is null) return;
        u.InterruptedAtUtc = null;
        if (u.State != UpdateState.Failed) u.LastError = null;
    }

    /// <summary>Forgets the interrupted installs: one that ended, or a newer version. A late result is no longer recognised either.</summary>
    private static void ClearInterruption(PendingUpdate u)
    {
        EndInterruptedHold(u);
        u.UserInstallRequestId = null;
        u.Interruptions = 0;
    }

    public static void MarkInstalled(PendingUpdate u, InstallResult result, DateTimeOffset now)
    {
        ClearInterruption(u);
        u.State = UpdateState.Installed;
        u.InstalledAtUtc = now;
        u.LastError = null;
        u.ReinstallOwed = null;
        // The failures before it are over; the next version starts with all its automatic retries.
        u.FailureCount = 0;
        u.FailedAtUtc = null;
        u.ForceCloseAtUtc = null;
        u.ForceCloseRequestedUtc = null;
        u.InstallRequested = false;
        u.PrioritizedUtc = null;
        u.BlockingProcesses = [];
        u.BlockingDetails = [];
        if (!string.IsNullOrWhiteSpace(result.InstalledVersion)) u.InstalledVersion = result.InstalledVersion;
        else if (u.AvailableVersion is not null) u.InstalledVersion = u.AvailableVersion;
        // Verified = the provider read the target version back after installing; an assumed version is not a verification,
        // and neither is a reading that made the provider install nothing: the scan read the same device differently.
        u.InstallVerified = !result.NothingInstalled
                            && !string.IsNullOrWhiteSpace(result.InstalledVersion) && !VersionComparer.IsUnknown(result.InstalledVersion)
                            && !string.IsNullOrWhiteSpace(u.AvailableVersion)
                            && VersionComparer.Compare(result.InstalledVersion, u.AvailableVersion) >= 0;
        u.NothingToInstall = result.NothingInstalled;
        u.RebootPending = result.RebootRequired;
        // The installed version stays the one still registered (the result's); Merge holds the update until it moves.
        u.AppRestartPending = result.AppRestartPending;
        u.InstallerBusyUntilUtc = null;
        ClearNetworkHold(u);
        ClearProcessesInUse(u);
        u.UninstallFailedVersion = null;
        ClearMislabeled(u);
        u.TechnologyMismatchVersion = null;
        ClearInstallProgress(u);
    }

    /// <summary>
    /// A partial upgrade (<see cref="InstallResult.PartialUpgrade"/>): winget moved the product to
    /// <see cref="InstallResult.InstalledVersion"/>, above the version before but below the target, because it has no
    /// installer of the installed copy's type for the target (PowerShell 7.6.9 -> 7.6.10 MSI; 7.7.0 is MSIX only). The
    /// reached version is installed - the caller records the history entry, event and toast for it - but the update for
    /// the target is not done: it goes back to Available with the new installed version, with no post-install grace that
    /// would hide the target (<see cref="PendingUpdate.InstalledAtUtc"/> stays unset) and no failure counted. The user's
    /// request and any licence to close applications belonged to this attempt and end with it.
    /// </summary>
    public static void MarkPartiallyInstalled(PendingUpdate u, InstallResult result, DateTimeOffset now)
    {
        ClearInterruption(u);
        u.State = UpdateState.Available;
        if (!string.IsNullOrWhiteSpace(result.InstalledVersion)) u.InstalledVersion = result.InstalledVersion;
        u.InstalledAtUtc = null;
        u.InstallVerified = false;
        u.NothingToInstall = false;
        u.RebootPending = false;
        u.AppRestartPending = false;
        u.LastError = null;
        u.ReinstallOwed = null;
        u.ForceCloseAtUtc = null;
        u.ForceCloseRequestedUtc = null;
        u.InstallRequested = false;
        u.PrioritizedUtc = null;
        u.BlockingProcesses = [];
        u.BlockingDetails = [];
        u.InstallerBusyUntilUtc = null;
        ClearNetworkHold(u);
        ClearProcessesInUse(u);
        u.UninstallFailedVersion = null;
        ClearMislabeled(u);
        u.TechnologyMismatchVersion = null;
        ClearInstallProgress(u);
    }

    public static void MarkFailed(PendingUpdate u, string error, DateTimeOffset now)
    {
        ClearInterruption(u);
        u.State = UpdateState.Failed;
        u.FailureCount++;
        u.FailedAtUtc = now;
        u.LastError = error;
        u.LastNotifiedUtc = null; // notify about the failure promptly
        u.ForceCloseAtUtc = null;
        u.ForceCloseRequestedUtc = null; // a new attempt must be asked for again
        u.InstallRequested = false;
        u.PrioritizedUtc = null;
        u.InstallerBusyUntilUtc = null; // the failure's own retry interval applies now
        ClearNetworkHold(u);
        u.InUseRetryUtc = null;
        u.InUseRefusals = 0;
        u.UninstallFailedVersion = null; // MarkPreviousUninstallFailed sets it again when that was the reason
        ClearMislabeled(u);
        u.TechnologyMismatchVersion = null;
        ClearInstallProgress(u);
    }

    /// <summary>
    /// The check at the install turn found winget's package mislabeled (<see cref="InstallerVersionCheck.Mislabeled"/>):
    /// the installer it would run carries <paramref name="installerVersion"/>, the installed version. Nothing was closed
    /// or started. Not a failure: no <see cref="PendingUpdate.FailureCount"/>, history entry, event or toast; the update
    /// goes back to Available (a queued attempt) with <paramref name="message"/> as its reason, and is not tried again
    /// automatically before <see cref="MislabeledRetryDelay"/> has passed (see <see cref="Decide"/>). A failed update whose
    /// retries were used up stays as the user left it otherwise: only "Install now" brought it here.
    /// </summary>
    public static void MarkMislabeled(PendingUpdate u, string installerVersion, string message, DateTimeOffset now)
    {
        if (u.State is UpdateState.Installing or UpdateState.Scheduled) u.State = UpdateState.Available;
        u.MislabeledUntilUtc = now + MislabeledRetryDelay;
        u.MislabeledInstallerVersion = installerVersion;
        u.LastError = message;
        u.ForceCloseAtUtc = null; // as in MarkInstallerBusy
        ClearInstallProgress(u);
    }

    private static void ClearMislabeled(PendingUpdate u)
    {
        u.MislabeledUntilUtc = null;
        u.MislabeledInstallerVersion = null;
    }

    /// <summary>
    /// winget refused the update's version because its installer is of another type than the installed copy (0x8A15008E,
    /// <see cref="InstallResult.TechnologyMismatch"/>) and the take-over is off. Nothing was installed. Not a failure: no
    /// <see cref="PendingUpdate.FailureCount"/>, history entry, event or toast; the update goes back to Available with
    /// <paramref name="message"/> as its reason (the tray's card shows it) and is held for that version (see
    /// <see cref="PendingUpdate.IsHeldAsTechnologyMismatch"/> and <see cref="Decide"/>) - without a time limit, since every
    /// attempt would be refused alike - until a newer version is offered (<see cref="Merge"/>), the take-over is switched on
    /// for the application, or the user asks for the install (<see cref="RequestInstall"/>). The user's request and its
    /// place in the queue end with this attempt: they would otherwise outlive a hold that may last weeks.
    /// </summary>
    public static void MarkTechnologyMismatch(PendingUpdate u, string message, DateTimeOffset now)
    {
        if (u.State is UpdateState.Installing or UpdateState.Scheduled) u.State = UpdateState.Available;
        u.TechnologyMismatchVersion = u.AvailableVersion;
        u.LastError = message;
        u.InstallRequested = false;
        u.PrioritizedUtc = null;
        u.ForceCloseAtUtc = null;
        u.ForceCloseRequestedUtc = null;
        ClearInstallProgress(u);
    }

    /// <summary>Ends a technology-mismatch hold and its reason (see <see cref="MarkTechnologyMismatch"/>).</summary>
    private static void ClearTechnologyMismatch(PendingUpdate u)
    {
        if (u.TechnologyMismatchVersion is null) return;
        u.TechnologyMismatchVersion = null;
        if (u.State != UpdateState.Failed) u.LastError = null;
    }

    /// <summary>
    /// The attempt found Windows Installer busy with another installation - the wait at the install turn ran out, or the
    /// installer was refused with MSI 1618 (<see cref="InstallResult.InstallerBusy"/>) - so nothing was installed. Not a
    /// failure: no <see cref="PendingUpdate.FailureCount"/>, no error, the user's deferrals, "Install now" and a "Close
    /// apps and update" untouched (it covers nothing the user opened since, see <see cref="CloseRequestCovers"/>). An
    /// announced forced close ends with the attempt: the user may well have reopened the application by the next one, and
    /// is then asked, and given the grace period, again. The update goes back to
    /// Available (a queued or running attempt) and is not tried again automatically before
    /// <see cref="InstallerBusyRetryDelay"/> has passed (see <see cref="Decide"/>); with
    /// <see cref="PendingUpdate.InstallRequested"/>, auto-install or a passed deadline it then installs as before.
    /// </summary>
    public static void MarkInstallerBusy(PendingUpdate u, DateTimeOffset now)
    {
        if (u.State is UpdateState.Installing or UpdateState.Scheduled) u.State = UpdateState.Available;
        u.InstallerBusyUntilUtc = now + InstallerBusyRetryDelay;
        u.InstallerBusySinceUtc ??= now;
        u.InstallerBusyRefusals++;
        u.ForceCloseAtUtc = null;
        ClearInstallProgress(u);
    }

    /// <summary>
    /// Whether an attempt that found Windows Installer busy is to be held (<see cref="MarkInstallerBusy"/>) or, Windows
    /// Installer having been busy for too long, counted as a failure after all: at least <see cref="MaxInstallerBusyHolds"/>
    /// such attempts in a row before this one and the first of them at least <see cref="InstallerBusyLimit"/> ago. Pure.
    /// </summary>
    public static bool HoldsForInstaller(PendingUpdate u, DateTimeOffset now) =>
        u.InstallerBusyRefusals < MaxInstallerBusyHolds || u.InstallerBusySinceUtc is not { } since || now - since < InstallerBusyLimit;

    /// <summary>
    /// Whether an attempt the network refused (<see cref="InstallResult.NetworkUnavailable"/>) is to be held
    /// (<see cref="MarkNetworkUnavailable"/>) or, the network having been unavailable for too long, counted as a failure
    /// after all: at least <see cref="MaxNetworkHolds"/> refusals in a row before this one and the first of them at least
    /// <see cref="NetworkHoldLimit"/> ago. Pure.
    /// </summary>
    public static bool HoldsForNetwork(PendingUpdate u, DateTimeOffset now) =>
        u.NetworkRefusals < MaxNetworkHolds || u.NetworkUnavailableSinceUtc is not { } since || now - since < NetworkHoldLimit;

    /// <summary>
    /// The attempt could not reach the download server (<see cref="InstallResult.NetworkUnavailable"/>), so nothing was
    /// installed. Not a failure: no <see cref="PendingUpdate.FailureCount"/>, history entry, event or toast. The update goes
    /// back to Available with <paramref name="message"/> as its reason, and no automatic install, close prompt or forced
    /// close happens before <see cref="NetworkRetryDelay"/> has passed (see <see cref="Decide"/>). The user's request, its
    /// place in the queue and a "Close apps and update" stay, as for a busy Windows Installer: the attempt is simply repeated.
    /// </summary>
    public static void MarkNetworkUnavailable(PendingUpdate u, string message, DateTimeOffset now)
    {
        if (u.State is UpdateState.Installing or UpdateState.Scheduled) u.State = UpdateState.Available;
        u.NetworkRetryUtc = now + NetworkRetryDelay;
        u.NetworkUnavailableSinceUtc ??= now;
        u.NetworkRefusals++;
        u.LastError = message;
        u.ForceCloseAtUtc = null; // as in MarkInstallerBusy
        ClearInstallProgress(u);
    }

    /// <summary>
    /// Ends the runs of attempts the network or a busy Windows Installer refused: an install, a failure and a newer version
    /// end both alike. (<see cref="PendingUpdate.InstallerBusyUntilUtc"/> is cleared by the callers.)
    /// </summary>
    private static void ClearNetworkHold(PendingUpdate u)
    {
        u.InstallerBusySinceUtc = null;
        u.InstallerBusyRefusals = 0;
        // The hold's reason goes with it, unless a failure has written its own since.
        if (u.NetworkRefusals > 0 && u.State != UpdateState.Failed) u.LastError = null;
        u.NetworkRetryUtc = null;
        u.NetworkUnavailableSinceUtc = null;
        u.NetworkRefusals = 0;
    }

    /// <summary>
    /// Whether an attempt whose installer refused to run while processes used its files is to be held
    /// (<see cref="MarkProcessesInUse"/>) or counted as a failure: after <see cref="MaxProcessesInUseHolds"/> such refusals in
    /// a row the install turn evidently cannot see what holds the installer. Pure.
    /// </summary>
    public static bool HoldsForProcessesInUse(PendingUpdate u) => u.InUseRefusals < MaxProcessesInUseHolds;

    /// <summary>
    /// The installer refused to run while processes used its files (<see cref="InstallResult.ProcessesInUse"/>), so nothing
    /// was installed. Not a failure: no <see cref="PendingUpdate.FailureCount"/>, history entry, event or toast. The
    /// executables still running in a user session (<paramref name="paths"/>) join the update's process names as path entries,
    /// so the next turn asks for them to be closed and closes only them; the automatic install waits
    /// <see cref="ProcessesInUseRetryDelay"/> (a prompt for them does not). The update goes back to Available with
    /// <paramref name="message"/> as its reason. A "Close apps and update" given for the processes the user was shown does not
    /// extend to these: they are asked about first. The user's request and its place in the queue stay.
    /// </summary>
    public static void MarkProcessesInUse(PendingUpdate u, IReadOnlyList<string> paths, string message, DateTimeOffset now)
    {
        if (u.State is UpdateState.Installing or UpdateState.Scheduled) u.State = UpdateState.Available;
        // New lists, never an edit of the ones a concurrent process check may be reading.
        var learned = new List<string>(u.InUseProcessPaths);
        var names = new List<string>(u.ProcessNames);
        foreach (var path in paths)
        {
            // Full paths only: a bare name would match a process of that name anywhere.
            if (string.IsNullOrWhiteSpace(path) || !Native.ProcessSelector.IsPathEntry(path) || learned.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            learned.Add(path);
            if (!names.Contains(path, StringComparer.OrdinalIgnoreCase)) names.Add(path);
        }
        u.InUseProcessPaths = learned;
        u.ProcessNames = names;
        u.InUseRetryUtc = now + ProcessesInUseRetryDelay;
        u.InUseRefusals++;
        u.LastError = message;
        // Neither a countdown nor a "Close apps and update" extends to processes the user was not shown.
        u.ForceCloseAtUtc = null;
        u.ForceCloseRequestedUtc = null;
        ClearInstallProgress(u);
    }

    /// <summary>Forgets the processes an installer named (and takes them out of the process names) and the wait for them.</summary>
    private static void ClearProcessesInUse(PendingUpdate u)
    {
        if (u.InUseRefusals > 0 && u.State != UpdateState.Failed) u.LastError = null;
        // A new list, never an edit of the one a concurrent process check may be reading.
        if (u.InUseProcessPaths.Count > 0)
        {
            var learned = u.InUseProcessPaths;
            u.ProcessNames = [.. u.ProcessNames.Where(e => !learned.Contains(e, StringComparer.OrdinalIgnoreCase))];
        }
        u.InUseProcessPaths = [];
        u.InUseRetryUtc = null;
        u.InUseRefusals = 0;
    }

    /// <summary>
    /// After <see cref="MarkFailed"/> for an install whose installed version's uninstaller failed
    /// (<see cref="InstallResult.PreviousUninstallFailed"/>): remembers that version, so the update is not retried
    /// automatically (see <see cref="Merge"/>) and stays out of "Update all" while it is installed
    /// (<see cref="PendingUpdate.NeedsManualUninstall"/>). The update's own Update button still tries.
    /// </summary>
    public static void MarkPreviousUninstallFailed(PendingUpdate u)
    {
        u.UninstallFailedVersion = string.IsNullOrWhiteSpace(u.InstalledVersion) ? null : u.InstalledVersion;
    }

    /// <summary>
    /// Parks the update until the blocking processes are gone. <paramref name="details"/> is what the service (SYSTEM)
    /// could read about each instance, so the tray dialog can say which of them it is not able to close itself.
    /// The user is asked now, so an earlier "Close apps and update" ends here and only the new answer counts; when it was
    /// overtaken by processes started since, that is remembered (<see cref="PendingUpdate.CloseAskedAgainUtc"/>).
    /// </summary>
    public static void MarkWaitingForClose(PendingUpdate u, IReadOnlyList<string> blocking, DateTimeOffset now, bool scheduleForcedClose,
        IReadOnlyList<BlockingProcessInfo>? details = null)
    {
        if (HasForceCloseRequest(u, now) && details is not null && !CloseRequestCovers(u, now, details)) u.CloseAskedAgainUtc = now;
        if (u.ForceCloseRequestedUtc <= now) u.ForceCloseRequestedUtc = null; // not a click that came in since the turn looked
        u.State = UpdateState.WaitingForClose;
        u.BlockingProcesses = [.. blocking];
        if (details is not null) u.BlockingDetails = [.. details];
        if (scheduleForcedClose && u.ForceCloseAtDeadline && u.IsPastDeadline(now) && u.ForceCloseAtUtc is null)
        {
            u.ForceCloseSinceUtc = now;
            u.ForceCloseAtUtc = now.AddMinutes(Math.Max(0, u.CloseGracePeriodMinutes));
        }
    }

    /// <summary>True when the installed version reported is already at or above the available version.</summary>
    public static bool IsSatisfied(PendingUpdate u) =>
        !VersionComparer.IsUnknown(u.InstalledVersion) && VersionComparer.Compare(u.InstalledVersion, u.AvailableVersion) >= 0;
}
