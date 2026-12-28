using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;

namespace Arkimentum.AppMonitor.Service.Policy;

/// <summary>
/// The rules of an application the take-over removed and could not install again (<see cref="PendingUpdate.ReinstallOwed"/>).
/// The record is made right before the removal and confirmed by a failed result; it ends with the application being
/// installed again, with a scan begun afterwards that finds it installed, with the word that nothing was removed, with
/// <see cref="Limit"/>, or with the application leaving the configuration. A result that says nothing about it - a
/// timeout, a tray agent that disconnected, an exception - does not end it. While it stands the update installs by itself
/// (nothing can be used, closed or kept waiting for in an application that is not there), with the retry interval and
/// limit of every failed update; after that the user's own Update still installs it. Pure.
/// </summary>
public static class OwedReinstalls
{
    /// <summary>
    /// How long after the removal the application is still installed again. Bounded, because from here an application the
    /// user has meanwhile decided to do without looks the same; the same week as <see cref="PolicyEngine.AppRestartPendingHold"/>.
    /// </summary>
    public static readonly TimeSpan Limit = TimeSpan.FromDays(7);

    public static bool IsExpired(PendingUpdate u, DateTimeOffset now) =>
        u.ReinstallOwed is { } owed && (owed.SinceUtc is not { } since || now - since >= Limit);

    /// <summary>
    /// Records that the application is about to be removed, or is missing after an attempt that ended at
    /// <paramref name="now"/>. The time of the first removal stays, so repeated failures do not extend <see cref="Limit"/>.
    /// The id may come from a tray agent: one that does not look like an id is replaced by the update's own.
    /// </summary>
    public static void Mark(PendingUpdate u, OwedReinstall reported, DateTimeOffset now)
    {
        u.ReinstallOwed = new OwedReinstall
        {
            WingetId = WingetIdentity.KeepReported(reported.WingetId, u.WingetIdAlternatives)
                       ?? WingetProvider.SplitIds(u.WingetId).FirstOrDefault() ?? string.Empty,
            InstallerType = string.Equals(reported.InstallerType, "msix", StringComparison.OrdinalIgnoreCase) ? "msix" : null,
            SinceUtc = u.ReinstallOwed?.SinceUtc ?? now,
            AsOfUtc = now,
        };
    }

    /// <summary>
    /// A failed attempt ended: with <see cref="InstallResult.ReinstallOwed"/> the application is missing; a failure that
    /// does not say so leaves an existing record, whose <see cref="OwedReinstall.AsOfUtc"/> moves on, since a scan that ran
    /// during the attempt may have read the copy it was about to remove. Returns whether something changed.
    /// </summary>
    public static bool RecordFailure(PendingUpdate u, InstallResult result, DateTimeOffset now)
    {
        if (result.Success || (result.ReinstallOwed ?? u.ReinstallOwed) is not { } owed) return false;
        Mark(u, owed, now);
        return true;
    }

    /// <summary>Whether a scan begun at <paramref name="scanStarted"/> may have read the application before it was removed.</summary>
    public static bool ScanPredates(PendingUpdate u, DateTimeOffset scanStarted) => u.ReinstallOwed?.AsOfUtc is { } asOf && scanStarted <= asOf;

    /// <summary>
    /// The scan found the application installed: nothing is owed any more, and the reason of the failed attempts goes with
    /// the record. The count of failures stays, so an update that keeps failing does not start over by this.
    /// </summary>
    public static void EndInstalled(PendingUpdate u)
    {
        u.ReinstallOwed = null;
        u.LastError = null;
        if (u.State == UpdateState.Failed && u.FailureCount < PolicyEngine.MaxAutomaticRetries) u.State = UpdateState.Available;
    }

    /// <summary>
    /// The attempt to install the application again found it installed and did nothing (the provider took the record back):
    /// the update is available like any other, and its next turn looks for running processes, which this one did not.
    /// Not a failure.
    /// </summary>
    public static void MarkFoundInstalled(PendingUpdate u, string? installedVersion)
    {
        if (u.State is UpdateState.Installing or UpdateState.Scheduled) u.State = UpdateState.Available;
        u.InstalledVersion = installedVersion ?? u.InstalledVersion;
        u.LastError = null;
        u.ForceCloseAtUtc = null;
        PolicyEngine.ClearInstallProgress(u);
    }

    /// <summary>
    /// For an update whose application is missing: whether it is kept. A failed one becomes available again under the same
    /// conditions as any other failed update.
    /// </summary>
    public static bool KeepMissing(PendingUpdate u, DateTimeOffset now)
    {
        if (u.ReinstallOwed is null || IsExpired(u, now)) return false;
        if (u.State == UpdateState.Failed && u.FailureCount < PolicyEngine.MaxAutomaticRetries && PolicyEngine.IsAutomaticRetryDue(u, now))
            u.State = UpdateState.Available;
        return true;
    }

    /// <summary>What a scan's "not installed" leaves to copy from the policy: everything but what identifies the package.</summary>
    internal static UpdateCheckResult KeepPackage(PendingUpdate u, UpdateCheckResult r) => r with { Source = u.Source, WingetId = u.WingetId, WingetUncorrelated = u.WingetUncorrelated };

    // ---------------------------------------------------------------- what is said about it

    /// <summary>The "failed" toast while the application is missing: that it is, first, and what happens next.</summary>
    public static (string Title, string Body) FailedNotification(PendingUpdate u) =>
        ($"{u.DisplayName} is not installed right now",
            $"{u.DisplayName} was removed for its update, and the new version could not be installed. " +
            (u.FailureCount < PolicyEngine.MaxAutomaticRetries ? "It will be installed again automatically; open AppMonitor to do it now." : "Open AppMonitor to install it again."));

    /// <summary>
    /// The error of an update in the device report: while the application is missing it says so even when the last attempt
    /// left no reason (one cut off by a restart).
    /// </summary>
    public static string? ReportedError(PendingUpdate u)
    {
        if (u.ReinstallOwed is null || u.State == UpdateState.Installing) return u.LastError;
        const string missing = "Removed for its update and not installed at the moment; it is to be installed again.";
        return string.IsNullOrWhiteSpace(u.LastError) ? missing : $"{missing} {u.LastError}";
    }
}
