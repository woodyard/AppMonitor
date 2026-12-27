using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Networking;
using Arkimentum.AppMonitor.Security;
using Arkimentum.AppMonitor.Versioning;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Service.Update;

/// <summary>What the self-updater did (or why it did nothing).</summary>
public enum AgentUpdateAction
{
    /// <summary>No feed configured and no cloud mirror available, or AgentAutoUpdate is off for a scheduled check.</summary>
    Disabled,
    /// <summary>The feed could not be read (network, malformed manifest, missing asset) or is refused (not https).</summary>
    NoManifest,
    /// <summary>The published version is not newer than the running one.</summary>
    UpToDate,
    /// <summary>The published version is newer than AgentTargetVersion, which pins this device.</summary>
    PinnedByTargetVersion,
    /// <summary>The manifest is for another channel than AgentUpdateChannel.</summary>
    ChannelMismatch,
    /// <summary>An update is available (returned by a check that does not install).</summary>
    UpdateAvailable,
    /// <summary>An application install is running; the agent will not replace itself now.</summary>
    Blocked,
    /// <summary>Download, hash verification or extraction failed; nothing was launched.</summary>
    Failed,
    /// <summary>The installer was started detached; this service is about to be stopped and replaced.</summary>
    Launched,
    /// <summary>--user-config testing mode: everything was verified but the installer was not started.</summary>
    WouldLaunch,
}

/// <param name="Action">Outcome of the check or update.</param>
/// <param name="Reason">Human-readable explanation, suitable for a log line or the console.</param>
/// <param name="Manifest">The resolved manifest, when there was one.</param>
/// <param name="PackageDirectory">Where the package was downloaded and extracted, when it got that far.</param>
public sealed record AgentUpdateOutcome(AgentUpdateAction Action, string Reason, ReleaseManifest? Manifest = null, string? PackageDirectory = null)
{
    public bool UpdateAvailable => Action is AgentUpdateAction.UpdateAvailable or AgentUpdateAction.Launched or AgentUpdateAction.WouldLaunch;
    public override string ToString() => $"{Action}: {Reason}";
}

/// <summary>Written before the installer is launched and read on the next start to report the outcome.</summary>
public sealed class AgentUpdateMarker
{
    public required string FromVersion { get; set; }
    public required string ToVersion { get; set; }
    public DateTimeOffset StartedUtc { get; set; }
    public string? PackageDirectory { get; set; }
    public string? Reason { get; set; }
}

public sealed class AgentUpdaterOptions
{
    public string StateDirectory { get; init; } = AgentSettings.DefaultStateDirectory;
    /// <summary>Testing mode (<c>--user-config</c>): resolve, download, verify and extract, but never launch the installer.</summary>
    public bool DryRun { get; init; }
    /// <summary>Test seam: HTTP handler used for both the feed and the package download.</summary>
    public HttpMessageHandler? Handler { get; init; }
    /// <summary>The service's own folder; the tray agent's files are installed next to it (<c>..\Tray</c>).</summary>
    public string ServiceDirectory { get; init; } = AppContext.BaseDirectory;
    /// <summary>How long the package download may stay silent before the update fails; the scan lock is held meanwhile.</summary>
    public TimeSpan DownloadIdleTimeout { get; init; } = BodyReader.DefaultIdleTimeout;
}

/// <summary>
/// The slice of the self-updater the <see cref="UpdateCoordinator"/> needs when a client (tray or admin console) asks
/// the agent to update itself. <see cref="AgentUpdater"/> implements it and takes the coordinator in its constructor,
/// so it is handed to the coordinator afterwards instead of being injected into it.
/// </summary>
public interface IAgentSelfUpdate
{
    /// <summary>What the last check or update concluded.</summary>
    AgentUpdateStatus Status { get; }

    /// <summary>Reads the feed and decides, without downloading anything.</summary>
    Task<AgentUpdateOutcome> CheckAsync(string reason, string? targetVersionOverride, CancellationToken ct);

    /// <summary>Checks and, when a newer release applies, downloads it, verifies it and starts its installer.</summary>
    Task<AgentUpdateOutcome> UpdateAsync(string reason, string? targetVersionOverride, CancellationToken ct);

    /// <summary>
    /// Non-null from the moment a newer release is being downloaded until the service is replaced (at most 30 minutes
    /// after the installer was started): what is happening, for a log line. Scans and installs wait meanwhile.
    /// </summary>
    string? ReplacementUnderway(DateTimeOffset now);
}

/// <summary>
/// Keeps the agent itself up to date: resolves a <see cref="ReleaseManifest"/> from the configured feed (or the cloud
/// API's mirror), decides whether it applies to this device, downloads and verifies the release zip and hands over to
/// the release's own <c>Install-ArkimentumAppMonitor.ps1</c>, which stops this service, replaces the files and starts it
/// again. See docs/SelfUpdate.md.
/// </summary>
public sealed class AgentUpdater : IAgentSelfUpdate
{
    private const string MarkerFileName = "update-pending.json";
    private const string UpdatesFolderName = "AgentUpdates";
    private const int KeepPackageFolders = 2;
    private static readonly TimeSpan MarkerTimeout = TimeSpan.FromMinutes(30);
    /// <summary>How far ahead of the clock a marker may be and still count: the clock may be corrected while the agent restarts.</summary>
    private static readonly TimeSpan MarkerClockTolerance = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger<AgentUpdater> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly SettingsProvider _settings;
    private readonly UpdateCoordinator _coordinator;
    private readonly AgentUpdaterOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Last-outcome memory, so a client (tray, admin console) can be told what the updater knows without running a
    // check of its own. Only ever read and written under _statusLock; nothing in the update mechanics depends on it.
    private readonly object _statusLock = new();
    private AgentUpdateOutcome? _lastOutcome;
    private DateTimeOffset? _lastCheckUtc;
    private bool _inProgress;
    private DateTimeOffset? _launchedUtc;

    public AgentUpdater(ILogger<AgentUpdater> logger, ILoggerFactory loggerFactory, SettingsProvider settings,
        UpdateCoordinator coordinator, AgentUpdaterOptions options)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _settings = settings;
        _coordinator = coordinator;
        _options = options;
    }

    /// <summary>Set by the cloud sync service: asks the cloud API for its release mirror when no feed URL is configured.</summary>
    public Func<string, CancellationToken, Task<ReleaseManifest?>>? CloudManifestResolver { get; set; }

    /// <summary>The running agent's informational version.</summary>
    public string CurrentVersion => UpdateCoordinator.ServiceVersion;

    public string UpdatesRoot => Path.Combine(_options.StateDirectory, UpdatesFolderName);
    public string MarkerPath => Path.Combine(_options.StateDirectory, MarkerFileName);

    /// <summary>
    /// What the last check or update concluded, for the state snapshot the service sends to tray agents and to the
    /// admin console. Before the first check this is just the running version and whether updates are allowed.
    /// </summary>
    public AgentUpdateStatus Status
    {
        get
        {
            lock (_statusLock)
            {
                return new AgentUpdateStatus
                {
                    RunningVersion = CurrentVersion,
                    LatestVersion = _lastOutcome?.Manifest?.Version,
                    UpdateAvailable = _lastOutcome?.UpdateAvailable == true,
                    InProgress = _inProgress,
                    LastCheckUtc = _lastCheckUtc,
                    // Only the outcomes that mean "the check could not conclude" become an error the user sees; being
                    // pinned, on another channel or simply up to date is not an error.
                    LastError = _lastOutcome?.Action is AgentUpdateAction.Failed or AgentUpdateAction.NoManifest or AgentUpdateAction.Disabled
                        ? _lastOutcome.Reason
                        : null,
                    Enabled = _settings.Current.AgentAutoUpdate,
                };
            }
        }
    }

    public string? ReplacementUnderway(DateTimeOffset now)
    {
        lock (_statusLock)
        {
            if (!_inProgress) return null;
            var version = _lastOutcome?.Manifest?.Version ?? "a newer release";
            if (_launchedUtc is not { } launched) return $"the agent update to {version} is being downloaded";
            // An installer that has not replaced the service after this long has failed; the agent carries on as it is.
            return now - launched < MarkerTimeout ? $"the agent is being replaced by {version}" : null;
        }
    }

    /// <summary>Records the outcome of a check or update so <see cref="Status"/> can report it, and passes it through.</summary>
    private AgentUpdateOutcome Remember(AgentUpdateOutcome outcome)
    {
        lock (_statusLock)
        {
            _lastOutcome = outcome;
            _lastCheckUtc = DateTimeOffset.UtcNow;
        }
        return outcome;
    }

    // =================================================================================================================
    // Decision
    // =================================================================================================================

    /// <summary>
    /// Pure policy: does <paramref name="manifest"/> apply to a device running <paramref name="currentVersion"/>?
    /// Channel must match, <paramref name="targetVersion"/> (AgentTargetVersion) is never exceeded, and being below
    /// <see cref="ReleaseManifest.MinimumSupportedVersion"/> is a warning, not a blocker. A manifest whose package is not
    /// fetched over https is refused here, wherever the manifest came from (feed or cloud API).
    /// </summary>
    public static AgentUpdateOutcome Decide(ReleaseManifest? manifest, string currentVersion, string? targetVersion, string? channel, ILogger? logger = null)
    {
        if (manifest is null) return new AgentUpdateOutcome(AgentUpdateAction.NoManifest, "No release manifest could be resolved");
        if (!ReleaseFeed.IsHttps(manifest.PackageUrl))
        {
            logger?.LogWarning("Agent update: the manifest of {Version} is refused because its packageUrl '{Package}' is not https", manifest.Version, manifest.PackageUrl);
            return new AgentUpdateOutcome(AgentUpdateAction.NoManifest, $"The release manifest of {manifest.Version} is refused: its packageUrl must be https");
        }

        var wanted = string.IsNullOrWhiteSpace(channel) ? "stable" : channel.Trim();
        var published = string.IsNullOrWhiteSpace(manifest.Channel) ? "stable" : manifest.Channel.Trim();
        if (!published.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            return new AgentUpdateOutcome(AgentUpdateAction.ChannelMismatch,
                $"Manifest {manifest.Version} is on the '{published}' channel but this device follows '{wanted}'", manifest);

        if (!string.IsNullOrWhiteSpace(manifest.MinimumSupportedVersion)
            && VersionComparer.Compare(currentVersion, manifest.MinimumSupportedVersion) < 0)
            logger?.LogWarning("Agent update: this agent ({Current}) is older than the minimum supported version {Minimum} published in the manifest; updating is required",
                currentVersion, manifest.MinimumSupportedVersion);

        if (!string.IsNullOrWhiteSpace(targetVersion))
        {
            if (VersionComparer.Compare(manifest.Version, targetVersion) > 0)
                return new AgentUpdateOutcome(AgentUpdateAction.PinnedByTargetVersion,
                    $"Manifest {manifest.Version} is newer than AgentTargetVersion {targetVersion.Trim()}; this device stays on {currentVersion}", manifest);
        }

        if (VersionComparer.Compare(manifest.Version, currentVersion) <= 0)
            return new AgentUpdateOutcome(AgentUpdateAction.UpToDate, $"Running {currentVersion}; the {published} channel offers {manifest.Version}", manifest);

        return new AgentUpdateOutcome(AgentUpdateAction.UpdateAvailable, $"{currentVersion} -> {manifest.Version} ({published})", manifest);
    }

    /// <summary>
    /// An update the installer could not finish can leave the service on the new release and the tray agent's files on
    /// the old one (a tray started again while its files were copied); the service then considers itself current for
    /// good. "Up to date" with the very release the service runs becomes a repair when the installed tray is another
    /// version: the same release is installed again. <paramref name="trayVersion"/> null = nothing to compare.
    /// </summary>
    public static AgentUpdateOutcome DecideRepair(AgentUpdateOutcome outcome, string currentVersion, string? trayVersion)
    {
        if (outcome.Action != AgentUpdateAction.UpToDate || outcome.Manifest is not { } manifest || string.IsNullOrWhiteSpace(trayVersion))
            return outcome;
        if (VersionComparer.Compare(manifest.Version, currentVersion) != 0 || VersionComparer.Compare(trayVersion, currentVersion) == 0)
            return outcome;
        return outcome with
        {
            Action = AgentUpdateAction.UpdateAvailable,
            Reason = $"The tray agent's files are {trayVersion.Trim()} but the service runs {currentVersion}; {manifest.Version} is installed again to repair them",
        };
    }

    /// <summary>
    /// Version of the tray agent installed next to the service (<c>&lt;InstallDir&gt;\Tray</c>), or null when there is none
    /// (a development run from the build output) or it cannot be read.
    /// </summary>
    public static string? InstalledTrayVersion(string serviceDirectory)
    {
        try
        {
            var path = Path.GetFullPath(Path.Combine(serviceDirectory, "..", "Tray", "Arkimentum.AppMonitor.Tray.dll"));
            if (!File.Exists(path)) return null;
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = (info.ProductVersion ?? info.FileVersion)?.Split('+')[0].Trim();
            return string.IsNullOrEmpty(version) ? null : version;
        }
        catch (Exception) { return null; }
    }

    // =================================================================================================================
    // Resolve / check / update
    // =================================================================================================================

    /// <summary>Resolves the manifest from the configured feed, or from the cloud API when no feed URL is set.</summary>
    public async Task<ReleaseManifest?> ResolveManifestAsync(AgentSettings settings, CancellationToken ct) =>
        (await ResolveManifestWithReasonAsync(settings, ct).ConfigureAwait(false)).Manifest;

    /// <summary>As <see cref="ResolveManifestAsync"/>, plus why the feed gave nothing (null when it did, or when it cannot say).</summary>
    private async Task<(ReleaseManifest? Manifest, string? Problem)> ResolveManifestWithReasonAsync(AgentSettings settings, CancellationToken ct)
    {
        var channel = string.IsNullOrWhiteSpace(settings.AgentUpdateChannel) ? "stable" : settings.AgentUpdateChannel.Trim();
        if (!string.IsNullOrWhiteSpace(settings.AgentUpdateFeedUrl))
        {
            using var feed = new ReleaseFeed(_logger, _options.Handler, settings.ProxyUrl);
            var manifest = await feed.ResolveAsync(settings.AgentUpdateFeedUrl, ct).ConfigureAwait(false);
            return (manifest, manifest is null ? feed.LastProblem : null);
        }
        if (CloudManifestResolver is not null && settings.CloudConfigured)
        {
            _logger.LogInformation("Agent update: no AgentUpdateFeedUrl configured; asking the cloud API for the {Channel} release", channel);
            return (await CloudManifestResolver(channel, ct).ConfigureAwait(false), null);
        }
        return (null, null);
    }

    /// <summary>Resolves and decides, without downloading anything (<c>--check-update</c>). Never runs during a scan.</summary>
    public async Task<AgentUpdateOutcome> CheckAsync(string reason, string? targetVersionOverride, CancellationToken ct) =>
        Remember(await _coordinator.ExclusiveOfScansAsync($"Agent update check ({reason})",
            () => CheckCoreAsync(reason, targetVersionOverride, ct), ct).ConfigureAwait(false));

    private async Task<AgentUpdateOutcome> CheckCoreAsync(string reason, string? targetVersionOverride, CancellationToken ct)
    {
        var settings = _settings.Current;
        if (string.IsNullOrWhiteSpace(settings.AgentUpdateFeedUrl) && !(settings.CloudConfigured && CloudManifestResolver is not null))
            return new AgentUpdateOutcome(AgentUpdateAction.Disabled, "No AgentUpdateFeedUrl is configured and the cloud connection is not available");

        _logger.LogInformation("Agent update check ({Reason}): running {Current}, channel {Channel}{Target}", reason, CurrentVersion,
            string.IsNullOrWhiteSpace(settings.AgentUpdateChannel) ? "stable" : settings.AgentUpdateChannel,
            string.IsNullOrWhiteSpace(targetVersionOverride ?? settings.AgentTargetVersion) ? "" : $", pinned to {targetVersionOverride ?? settings.AgentTargetVersion}");

        ReleaseManifest? manifest;
        string? problem;
        try { (manifest, problem) = await ResolveManifestWithReasonAsync(settings, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Agent update: could not read the release feed {Url}", settings.AgentUpdateFeedUrl);
            return new AgentUpdateOutcome(AgentUpdateAction.NoManifest, "The release feed could not be read: " + ex.Message);
        }

        var outcome = Decide(manifest, CurrentVersion, targetVersionOverride ?? settings.AgentTargetVersion, settings.AgentUpdateChannel, _logger);
        // "No release manifest could be resolved" alone sent the user to the service log; the tray shows the reason.
        if (outcome.Action == AgentUpdateAction.NoManifest && problem is not null) outcome = outcome with { Reason = $"{outcome.Reason}: {problem}" };
        outcome = DecideRepair(outcome, CurrentVersion, InstalledTrayVersion(_options.ServiceDirectory));
        _logger.LogInformation("Agent update decision: {Outcome}", outcome);
        return outcome;
    }

    /// <summary>
    /// The full pipeline: resolve, decide, download, verify SHA-256, extract, and hand over to the release's installer.
    /// Safe to call concurrently - only one run at a time; never throws. Waits for a running scan and keeps scans out
    /// meanwhile; once the installer is started they stay held until the restart (<see cref="ReplacementUnderway"/>).
    /// </summary>
    public async Task<AgentUpdateOutcome> UpdateAsync(string reason, string? targetVersionOverride, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
            return new AgentUpdateOutcome(AgentUpdateAction.Blocked, "An agent update is already running");
        // _inProgress is raised by UpdateCoreAsync once the check has found a newer release, not here: a check that ends
        // "up to date" replaces nothing, and until the feed is read the version being installed is not known yet (the
        // last outcome may still name an older release, which clients would show as "Updating to <old version>").
        try
        {
            return Remember(await _coordinator.ExclusiveOfScansAsync($"Agent update ({reason})",
                () => UpdateCoreAsync(reason, targetVersionOverride, ct), ct).ConfigureAwait(false));
        }
        finally
        {
            // Launched means the installer is running and this service is about to be replaced: the update is still
            // in progress as far as any client is concerned, so the flag stays up until the agent restarts.
            bool cleared;
            lock (_statusLock)
            {
                cleared = _inProgress && _lastOutcome?.Action != AgentUpdateAction.Launched;
                _inProgress = _lastOutcome?.Action == AgentUpdateAction.Launched;
                _launchedUtc = _inProgress ? DateTimeOffset.UtcNow : null;
            }
            _gate.Release();
            // A download or verification that failed takes the banner down in every client, not at the next scan.
            if (cleared) _ = BroadcastStatusAsync();
        }
    }

    private async Task<AgentUpdateOutcome> UpdateCoreAsync(string reason, string? targetVersionOverride, CancellationToken ct)
    {
        try
        {
            var outcome = await CheckCoreAsync(reason, targetVersionOverride, ct).ConfigureAwait(false);
            if (outcome.Action != AgentUpdateAction.UpdateAvailable) return outcome;
            var manifest = outcome.Manifest!;

            // Only an install that has begun stands in the way; updates still waiting for their turn or for Windows
            // Installer stay queued once the replacement is announced below, and are installed by the new release.
            if (_coordinator.RunningInstall is { } installing)
            {
                _logger.LogInformation("Agent update to {Version} postponed: {App} is being installed", manifest.Version, installing);
                return outcome with { Action = AgentUpdateAction.Blocked, Reason = $"{installing} is being installed; the agent update is postponed" };
            }
            if (File.Exists(MarkerPath) && ReadMarker() is { } pending && IsMarkerCurrent(pending.StartedUtc, DateTimeOffset.UtcNow))
                return outcome with { Action = AgentUpdateAction.Blocked, Reason = $"An update to {pending.ToVersion} started {pending.StartedUtc:u} is still in progress" };

            // From here the agent is being replaced: clients see "Updating to <this manifest's version>" straight away.
            lock (_statusLock)
            {
                _lastOutcome = outcome;
                _lastCheckUtc = DateTimeOffset.UtcNow;
                _inProgress = true;
            }
            _ = BroadcastStatusAsync();

            // A new folder for every attempt, made by this process: nothing that was there before can end up in the installation.
            var directory = Path.Combine(UpdatesRoot, $"{SafeName(manifest.Version)}-{Guid.NewGuid().ToString("N")[..8]}");
            var zipPath = Path.Combine(directory, $"Arkimentum.AppMonitor-{SafeName(manifest.Version)}.zip");
            try
            {
                CreatePackageFolder(directory);
                await DownloadAsync(manifest, zipPath, ct).ConfigureAwait(false);
                // Hashed and extracted through one handle that lets nobody else write: what is installed is what was verified.
                using var package = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var sha = Convert.ToHexString(await SHA256.HashDataAsync(package, ct).ConfigureAwait(false)).ToLowerInvariant();
                if (!sha.Equals(manifest.Sha256?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogError("Agent update: SHA-256 mismatch for {Package} - manifest says {Expected}, the download is {Actual}; the file is deleted and the update is abandoned",
                        manifest.PackageUrl, manifest.Sha256, sha);
                    package.Dispose();
                    DiscardPackage(directory);
                    return outcome with { Action = AgentUpdateAction.Failed, Reason = "SHA-256 of the downloaded package does not match the manifest" };
                }
                _logger.LogInformation("Agent update: downloaded {Package} ({Bytes} bytes) to {Path}; SHA-256 verified",
                    manifest.PackageUrl, package.Length, zipPath);

                Extract(package, directory);
                var script = Path.Combine(directory, "Install-ArkimentumAppMonitor.ps1");
                var serviceExe = Path.Combine(directory, "Service", "Arkimentum.AppMonitor.Service.exe");
                if (!File.Exists(script) || !File.Exists(serviceExe))
                {
                    _logger.LogError("Agent update: the package {Path} does not contain Install-ArkimentumAppMonitor.ps1 and Service\\Arkimentum.AppMonitor.Service.exe; the update is abandoned", zipPath);
                    package.Dispose();
                    DiscardPackage(directory);
                    return outcome with { Action = AgentUpdateAction.Failed, Reason = "The release package is not a complete AppMonitor release" };
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { DiscardPackage(directory); throw; }
            catch (Exception ex)
            {
                DiscardPackage(directory);
                _logger.LogError(ex, "Agent update: downloading or extracting {Package} failed", manifest.PackageUrl);
                return outcome with { Action = AgentUpdateAction.Failed, Reason = "Download or extraction failed: " + ex.Message };
            }

            // No install can begin since the replacement was announced (RunningInstallers.TryBegin asks for it), but one
            // may have begun between the check above and the announcement. Asked after the announcement, so either this
            // sees that install or the install sees the replacement.
            if (_coordinator.RunningInstall is { } begun)
            {
                _logger.LogInformation("Agent update to {Version} postponed: the install of {App} began while the package was downloaded", manifest.Version, begun);
                // Tried again in a few minutes, with a download of its own.
                DiscardPackage(directory);
                return outcome with { Action = AgentUpdateAction.Blocked, Reason = $"{begun} is being installed; the agent update is postponed" };
            }

            WriteMarker(new AgentUpdateMarker
            {
                FromVersion = CurrentVersion,
                ToVersion = manifest.Version,
                StartedUtc = DateTimeOffset.UtcNow,
                PackageDirectory = directory,
                Reason = reason,
            });
            CleanOldPackages(directory);

            if (_options.DryRun)
            {
                _logger.LogWarning("Agent update: TESTING MODE (--user-config) - the package for {Version} is verified in {Directory}, but the installer is NOT started. " +
                                   "The real service would now run: powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"{Script}\" -SourceRoot \"{Directory}\" -NoSampleApps -SkipPrerequisites",
                    manifest.Version, directory, Path.Combine(directory, "Install-ArkimentumAppMonitor.ps1"), directory);
                TryDelete(MarkerPath);
                return outcome with { Action = AgentUpdateAction.WouldLaunch, Reason = $"Verified {manifest.Version} in {directory}; the installer is not started in testing mode", PackageDirectory = directory };
            }

            if (!LaunchInstaller(directory, out var error))
            {
                TryDelete(MarkerPath);
                return outcome with { Action = AgentUpdateAction.Failed, Reason = "The installer could not be started: " + error, PackageDirectory = directory };
            }
            _coordinator.RecordEvent(ReportedEventKind.AgentUpdated, null, $"Agent update to {manifest.Version} started ({reason})", CurrentVersion, manifest.Version);
            return outcome with { Action = AgentUpdateAction.Launched, Reason = $"Installer for {manifest.Version} started; the service is about to restart", PackageDirectory = directory };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent update failed");
            return new AgentUpdateOutcome(AgentUpdateAction.Failed, ex.Message);
        }
    }

    /// <summary>Tells every connected client that the status changed; a scheduled or cloud-requested update has no one waiting for an answer.</summary>
    private async Task BroadcastStatusAsync()
    {
        try { await _coordinator.BroadcastStateAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Agent update: could not broadcast the status"); }
    }

    /// <summary>
    /// The folder an update is downloaded and extracted to. The service gives it its own permissions, SYSTEM and administrators
    /// only, rather than relying on those of the folder above; in testing mode it is an ordinary folder.
    /// </summary>
    private void CreatePackageFolder(string directory)
    {
        if (_options.DryRun || !UpdateCoordinator.IsRunningAsSystem)
        {
            Directory.CreateDirectory(directory);
            return;
        }
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(account, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).Create(security);
    }

    /// <summary>Every attempt has a folder of its own, so one that is not installed goes at once instead of piling up with the retries.</summary>
    private void DiscardPackage(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception ex) { _logger.LogDebug(ex, "Agent update: could not remove {Path}", directory); }
    }

    private async Task DownloadAsync(ReleaseManifest manifest, string zipPath, CancellationToken ct)
    {
        var origin = new Uri(manifest.PackageUrl, UriKind.Absolute).GetLeftPart(UriPartial.Authority);
        using var client = new CloudClient(_loggerFactory.CreateLogger<CloudClient>(), origin, _settings.Current.ProxyUrl, _options.Handler) { DownloadIdleTimeout = _options.DownloadIdleTimeout };
        var progress = new Progress<string>(line => _logger.LogDebug("Agent update: {Line}", line));
        _logger.LogInformation("Agent update: downloading {Package} to {Path}", manifest.PackageUrl, zipPath);
        await client.DownloadAsync(manifest.PackageUrl, zipPath, progress, ct).ConfigureAwait(false);
    }

    private void Extract(FileStream package, string directory)
    {
        package.Position = 0;
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        zip.ExtractToDirectory(directory, overwriteFiles: false);
        _logger.LogInformation("Agent update: extracted {Zip} to {Directory}", Path.GetFileName(package.Name), directory);
    }

    /// <summary>
    /// Starts the release's installer detached and does not wait: it stops this service, mirrors the new binaries over
    /// the install folder and starts the service again. cmd.exe only provides the output redirection to install.log -
    /// redirecting the pipes here would break the moment this process is stopped by the script itself.
    /// </summary>
    private bool LaunchInstaller(string directory, out string? error)
    {
        var script = Path.Combine(directory, "Install-ArkimentumAppMonitor.ps1");
        var log = Path.Combine(directory, "install.log");
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell)) powershell = "powershell.exe";
        var arguments = $"/d /s /c \"\"{powershell}\" -NoProfile -ExecutionPolicy Bypass -File \"{script}\" -SourceRoot \"{directory}\" " +
                        $"-NoSampleApps -SkipPrerequisites > \"{log}\" 2>&1\"";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = directory,
            };
            var process = Process.Start(psi);
            _logger.LogWarning("Agent update: started the installer (pid {Pid}) from {Directory}; this service will be stopped and replaced. Output goes to {Log}",
                process?.Id, directory, log);
            process?.Dispose();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent update: could not start the installer from {Directory}", directory);
            error = ex.Message;
            return false;
        }
    }

    // =================================================================================================================
    // Marker + housekeeping
    // =================================================================================================================

    /// <summary>
    /// Called once at start: reports the outcome of an update that was launched before the last stop. A version that
    /// moved is logged (and reported) as AgentUpdated; a marker older than 30 minutes with an unchanged version is a
    /// failed update.
    /// </summary>
    public void ProcessStartupMarker()
    {
        var marker = ReadMarker();
        if (marker is null) return;
        // A repair (DecideRepair: the release the service runs, installed again) is done once the tray's files match.
        if (VersionComparer.Compare(marker.FromVersion, marker.ToVersion) == 0
            && VersionComparer.Compare(CurrentVersion, marker.ToVersion) == 0
            && InstalledTrayVersion(_options.ServiceDirectory) is { } tray
            && VersionComparer.Compare(tray, CurrentVersion) == 0)
        {
            _logger.LogInformation("Agent files repaired: the tray agent is {Version} again, like the service (started {Started:u})", CurrentVersion, marker.StartedUtc);
            _coordinator.RecordEvent(ReportedEventKind.AgentUpdated, null, $"Agent files repaired ({CurrentVersion}): the tray agent had been left on another release", marker.FromVersion, CurrentVersion);
            TryDelete(MarkerPath);
            return;
        }
        if (VersionComparer.Compare(CurrentVersion, marker.ToVersion) >= 0 && !CurrentVersion.Equals(marker.FromVersion, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Agent updated: {From} -> {To} (started {Started:u}, {Reason})", marker.FromVersion, CurrentVersion, marker.StartedUtc, marker.Reason ?? "scheduled");
            _coordinator.RecordEvent(ReportedEventKind.AgentUpdated, null, $"Agent updated to {CurrentVersion}", marker.FromVersion, CurrentVersion);
            TryDelete(MarkerPath);
            return;
        }
        if (!IsMarkerCurrent(marker.StartedUtc, DateTimeOffset.UtcNow))
        {
            _logger.LogError("Agent update to {To} failed: the agent is still {Current} more than {Minutes} minutes after the installer was started ({Started:u}). See {Log}",
                marker.ToVersion, CurrentVersion, (int)MarkerTimeout.TotalMinutes, marker.StartedUtc,
                marker.PackageDirectory is null ? "the AgentUpdates folder" : Path.Combine(marker.PackageDirectory, "install.log"));
            _coordinator.RecordEvent(ReportedEventKind.AgentUpdated, null, $"Agent update to {marker.ToVersion} failed; still running {CurrentVersion}", marker.FromVersion, marker.ToVersion);
            TryDelete(MarkerPath);
            return;
        }
        _logger.LogInformation("Agent update to {To} is still in progress (started {Started:u})", marker.ToVersion, marker.StartedUtc);
    }

    /// <summary>
    /// Whether an update that started at <paramref name="startedUtc"/> may still be running. A start in the future says nothing
    /// (the clock was wrong when it was written, or is now) and must not hold up every later update until that time comes. Pure.
    /// </summary>
    public static bool IsMarkerCurrent(DateTimeOffset startedUtc, DateTimeOffset now) =>
        now - startedUtc < MarkerTimeout && startedUtc - now <= MarkerClockTolerance;

    public AgentUpdateMarker? ReadMarker()
    {
        try
        {
            return File.Exists(MarkerPath) ? JsonSerializer.Deserialize<AgentUpdateMarker>(File.ReadAllText(MarkerPath), Json) : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Agent update: the marker file {Path} is unreadable and will be ignored", MarkerPath);
            TryDelete(MarkerPath);
            return null;
        }
    }

    private void WriteMarker(AgentUpdateMarker marker)
    {
        try
        {
            AtomicFile.Write(MarkerPath, JsonSerializer.SerializeToUtf8Bytes(marker, Json));
            _logger.LogInformation("Agent update: {From} -> {To} recorded in {Path}", marker.FromVersion, marker.ToVersion, MarkerPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Agent update: could not write {Path}; the outcome will not be reported after the restart", MarkerPath);
        }
    }

    /// <summary>Keeps the two most recent package folders (plus the one being installed) and deletes the rest.</summary>
    private void CleanOldPackages(string? keep)
    {
        try
        {
            if (!Directory.Exists(UpdatesRoot)) return;
            var stale = new DirectoryInfo(UpdatesRoot).GetDirectories()
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .Skip(KeepPackageFolders)
                .Where(d => keep is null || !d.FullName.Equals(keep, StringComparison.OrdinalIgnoreCase));
            foreach (var dir in stale)
            {
                try { dir.Delete(recursive: true); _logger.LogInformation("Agent update: removed the old package folder {Path}", dir.FullName); }
                catch (Exception ex) { _logger.LogDebug(ex, "Agent update: could not remove {Path}", dir.FullName); }
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Agent update: package cleanup failed"); }
    }

    private void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) { _logger.LogDebug(ex, "Could not delete {Path}", path); }
    }

    private static string SafeName(string version) =>
        string.Concat(version.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    /// <summary>Computes the SHA-256 of a local file as lower-case hex (used by the tests and by --check-update diagnostics).</summary>
    public static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
