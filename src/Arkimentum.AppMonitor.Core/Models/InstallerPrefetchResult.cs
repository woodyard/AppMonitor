namespace Arkimentum.AppMonitor.Models;

/// <summary>
/// The outcome of downloading an update's installer ahead of its install (<c>WingetProvider.PrefetchInstallerAsync</c>):
/// the file in winget's download folder, under the installer's SHA-256, where the following <c>winget upgrade</c> (or
/// <c>install</c>) finds it and does not download again. Crosses the pipe from a tray that downloaded it in its user's
/// session (<see cref="Ipc.UserPrefetchResultMessage"/>), hence settable properties.
/// </summary>
public sealed class InstallerPrefetchResult
{
    /// <summary>The installer is on disk where winget looks for it (<see cref="FilePath"/>).</summary>
    public bool Success { get; set; }

    /// <summary>
    /// Downloading ahead does not apply: not a winget update, an MSIX package (winget streams those), a version that cannot
    /// be named. Nothing was downloaded; the install goes as before.
    /// </summary>
    public bool NotApplicable { get; set; }

    /// <summary>The download server could not be reached (see <see cref="InstallResult.NetworkUnavailable"/>).</summary>
    public bool NetworkUnavailable { get; set; }

    /// <summary>
    /// On a failure: the installer was downloaded and verified all the same, and only could not be put where winget looks
    /// for it. The take-over needs to know that the download works, not where the file is. Stays within the process.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Downloaded { get; set; }

    /// <summary>The installer's path: <c>&lt;winget temp&gt;\&lt;id&gt;.&lt;version&gt;\&lt;sha256&gt;</c>.</summary>
    public string? FilePath { get; set; }

    /// <summary>The winget id the installer was downloaded for.</summary>
    public string? WingetId { get; set; }

    /// <summary>The version downloaded (the update's available version).</summary>
    public string? Version { get; set; }

    /// <summary>winget's installer type for the selection ("exe", "msi", "inno", ...), for the log.</summary>
    public string? InstallerType { get; set; }

    /// <summary>The installer's size in bytes.</summary>
    public long? Bytes { get; set; }

    /// <summary>What happened, for the log and, on a failure, the reason the agent asks first and downloads afterwards.</summary>
    public string? Message { get; set; }

    public int ExitCode { get; set; }

    public static InstallerPrefetchResult Skip(string message) => new() { NotApplicable = true, Message = message };

    public static InstallerPrefetchResult Fail(string message, int exitCode = 0, bool network = false) =>
        new() { Message = message, ExitCode = exitCode, NetworkUnavailable = network };
}
