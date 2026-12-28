using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Providers;

namespace Arkimentum.AppMonitor.Tray.Services;

/// <summary>
/// The provider options of the work this agent does in the user's session, built from the service's request. The proxy and
/// the extra winget arguments must be the same for a scan, a download ahead and an install: an update found through the
/// configured proxy could otherwise not be downloaded.
/// </summary>
public static class UserProviderOptions
{
    public static ProviderOptions ForScan(RunUserScanMessage message, string downloadDirectory, string installerLogDirectory) => new()
    {
        WingetEnabled = message.WingetEnabled,
        WebSourcesEnabled = message.WebSourcesEnabled,
        ProxyUrl = NullIfBlank(message.ProxyUrl),
        WingetGlobalArgs = NullIfBlank(message.WingetGlobalArgs),
        WingetIncludeUnknown = message.WingetIncludeUnknown,
        DownloadDirectory = downloadDirectory,
        InstallerLogDirectory = installerLogDirectory,
        SkipInstalledDependencies = true,
    };

    /// <summary>The proxy and the arguments are null from a service older than 1.1.59, and unknown versions are off from one before 1.1.61.</summary>
    public static ProviderOptions ForInstall(RunUserInstallMessage message, string downloadDirectory, string installerLogDirectory) => new()
    {
        WingetEnabled = true,
        WebSourcesEnabled = true,
        ProxyUrl = NullIfBlank(message.ProxyUrl),
        WingetGlobalArgs = NullIfBlank(message.WingetGlobalArgs),
        WingetIncludeUnknown = message.WingetIncludeUnknown,
        DownloadDirectory = downloadDirectory,
        InstallerLogDirectory = installerLogDirectory,
        SkipInstalledDependencies = true,
        InstallTimeout = TimeSpan.FromMinutes(Math.Max(1, message.TimeoutMinutes)),
    };

    /// <summary>As <see cref="ForInstall"/>; only winget installers are downloaded ahead.</summary>
    public static ProviderOptions ForPrefetch(RunUserPrefetchMessage message, string downloadDirectory, string installerLogDirectory) => new()
    {
        WingetEnabled = true,
        WebSourcesEnabled = false,
        ProxyUrl = NullIfBlank(message.ProxyUrl),
        WingetGlobalArgs = NullIfBlank(message.WingetGlobalArgs),
        DownloadDirectory = downloadDirectory,
        InstallerLogDirectory = installerLogDirectory,
        InstallTimeout = TimeSpan.FromMinutes(Math.Max(1, message.TimeoutMinutes)),
    };

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
