namespace Arkimentum.AppMonitor.Models;

/// <summary>
/// An application the agent itself removed and still has to install again: the take-over (<c>WingetReplaceOnMismatch</c>)
/// uninstalled the current copy and the new one is not on the device. Without this record the next scan would simply find
/// the application "not installed", drop its update, and nothing would ever bring it back. Travels with a failed
/// <see cref="InstallResult"/> (from a tray agent for a per-user install) and is kept on the <see cref="PendingUpdate"/>
/// until the application is installed again. It names what the attempt has to repeat: the same package with the same type
/// of installer, in the update's own context. Immutable, so clones of an update may share it. Added after 1.1.60.
/// </summary>
public sealed record OwedReinstall
{
    /// <summary>The winget id the take-over installs (one of the update's ids, not necessarily the first).</summary>
    public string WingetId { get; init; } = string.Empty;

    /// <summary>"msix" when the replacement was an MSIX installer; null for every other type.</summary>
    public string? InstallerType { get; init; }

    /// <summary>When the application was removed; set by the service. The record ends some days after it.</summary>
    public DateTimeOffset? SinceUtc { get; init; }

    /// <summary>
    /// The end of the last attempt that left the application missing (or the moment before the removal); set by the
    /// service. A scan that began earlier may have read the old copy and does not end the record.
    /// </summary>
    public DateTimeOffset? AsOfUtc { get; init; }
}
