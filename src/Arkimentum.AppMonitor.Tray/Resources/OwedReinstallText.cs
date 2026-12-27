using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Tray.Infrastructure;

namespace Arkimentum.AppMonitor.Tray.Resources;

/// <summary>
/// What the card of an application says that was removed for its update and is not installed again yet
/// (<see cref="PendingUpdate.ReinstallOwed"/>): first that it is gone, then what happens next. Free of WPF, so the wording is testable.
/// </summary>
public static class OwedReinstallText
{
    /// <summary>The status line, or null for the states whose own line says enough (installing, installed, waiting for the user).</summary>
    public static string? Status(PendingUpdate u, DateTimeOffset now)
    {
        if (u.ReinstallOwed is null) return null;
        return u.State switch
        {
            UpdateState.Available when u.InstallerBusyUntilUtc is { } busy && u.IsHeldForInstaller(now)
                => $"{Removed} Another installation was in progress; it will be installed again after {TimeFormat.Absolute(busy)}.",
            UpdateState.Available when u.NetworkRetryUtc is { } offline && u.IsHeldForNetwork(now)
                => $"{Removed} The network was unavailable; it will be installed again after {TimeFormat.Absolute(offline)}.",
            UpdateState.Available when u.InUseRetryUtc is { } inUse && u.IsHeldForProcessesInUse(now)
                => $"{Removed} The installer found files in use; it will be installed again after {TimeFormat.Absolute(inUse)}.",
            UpdateState.Deferred when u.DeferredUntilUtc is { } until => $"{Removed} It will be installed again after {TimeFormat.Absolute(until)}.",
            UpdateState.Available or UpdateState.Deferred or UpdateState.Scheduled => $"{Removed} It will be installed again shortly.",
            UpdateState.Failed when u.FailureCount < PendingUpdate.MaxAutomaticRetries
                => $"{Removed} Installing it again failed; it will be tried again automatically, or choose {Install} to do it now.",
            UpdateState.Failed => $"{Removed} Installing it again failed; choose {Install} to try once more.",
            _ => null,
        };
    }

    /// <summary>The pill's label: there is nothing to update.</summary>
    public const string Install = "Install";

    /// <summary>Stands for the installed version on the card.</summary>
    public const string NotInstalled = "not installed";

    private const string Removed = "Removed for its update and not installed right now.";

    /// <summary>Whether the application is missing as far as the card shows it.</summary>
    public static bool IsMissing(PendingUpdate u) => u.ReinstallOwed is not null && u.State is not UpdateState.Installed;
}
