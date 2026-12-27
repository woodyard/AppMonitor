using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Inventory;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Networking;
using Arkimentum.AppMonitor.Providers;
using Arkimentum.AppMonitor.Service.Policy;
using Arkimentum.AppMonitor.Service.Update;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Service.Cloud;

public sealed class CloudSyncOptions
{
    /// <summary>State directory the credential, the configuration cache and cloud-status.json live in.</summary>
    public string StateDirectory { get; init; } = AgentSettings.DefaultStateDirectory;
    /// <summary>Testing mode (<c>--user-config</c>): the agent updater never launches the installer.</summary>
    public bool DryRun { get; init; }
    /// <summary>Command-line entry points (<c>--cloud-enroll</c>, <c>--report-now</c>) resolve the service but do not run the loop.</summary>
    public bool CliOnly { get; init; }
}

/// <summary>
/// Connects the device to an organization in the AppMonitor cloud service: enrolls once, polls the organization
/// configuration into <see cref="CloudConfigCache"/> (which the configuration reader layers between policy and local
/// preferences), executes the commands an administrator queued, and reports inventory, update state and events back.
/// Every failure is logged and retried with an exponential back-off; nothing here can stop the service from working
/// offline.
/// </summary>
public sealed class CloudSyncService : BackgroundService
{
    private static readonly TimeSpan LoopInterval = TimeSpan.FromSeconds(15);
    /// <summary>How long a report waits for the tray agents to report their user-scope winget packages.</summary>
    private static readonly TimeSpan UserPackageListTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinServerPollInterval = TimeSpan.FromSeconds(60);
    /// <summary>The API takes 1000 events and 200 acknowledgements per report; stay below that.</summary>
    private const int MaxEventsPerReport = 500, MaxAcksPerReport = 200;
    /// <summary>Events kept while no report gets through; the oldest go first.</summary>
    private const int MaxPendingEvents = 2000;

    private readonly ILogger<CloudSyncService> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly SettingsProvider _settings;
    private readonly UpdateCoordinator _coordinator;
    private readonly CloudConfigCache _cache;
    private readonly DeviceCredentialStore _credentials;
    private readonly InstalledAppScanner _scanner;
    private readonly ICatalogProvider _catalog;
    private readonly AgentUpdater _updater;
    private readonly CloudSyncOptions _options;
    private readonly CloudStatusFile _statusFile;
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>Serializes the loop's poll with the on-demand pull a requested scan makes (<see cref="RefreshConfigAsync"/>).</summary>
    private readonly SemaphoreSlim _pollLock = new(1, 1);

    private CloudClient? _client;
    private string? _clientUrl;
    private DeviceCredential? _credential;
    private string? _etag;
    private CloudStatus _status = new();
    private bool _forceEnroll;
    private bool _loggedDisabled;
    private bool _loggedMissingKey;
    private int _failures;
    private DateTimeOffset _retryAfterUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _nextConfigUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _nextReportUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _nextAgentCheckUtc = DateTimeOffset.MinValue;
    private TimeSpan? _serverPollInterval;
    private volatile bool _reportRequested;

    private readonly ProcessedCommands _processedCommands;
    private readonly WaitingUpdateCommands _waitingUpdate;
    private DateTimeOffset _nextUpdateCommandTryUtc = DateTimeOffset.MinValue;
    private readonly ReportBacklog<Guid> _pendingAcks = new(MaxAcksPerReport, ProcessedCommands.Capacity);
    private readonly ReportBacklog<ReportedEvent> _pendingEvents = new(MaxEventsPerReport, MaxPendingEvents);
    private DateTimeOffset? _discoveryStamp;
    private IReadOnlyList<DiscoveredApp> _discovered = [];

    public CloudSyncService(ILogger<CloudSyncService> logger, ILoggerFactory loggerFactory, SettingsProvider settings, UpdateCoordinator coordinator,
        CloudConfigCache cache, DeviceCredentialStore credentials, InstalledAppScanner scanner, ICatalogProvider catalog,
        AgentUpdater updater, CloudSyncOptions options)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _settings = settings;
        _coordinator = coordinator;
        _cache = cache;
        _credentials = credentials;
        _scanner = scanner;
        _catalog = catalog;
        _updater = updater;
        _options = options;
        _statusFile = new CloudStatusFile(logger, options.StateDirectory);
        _status = _statusFile.Load() ?? new CloudStatus();
        _processedCommands = new ProcessedCommands(logger, options.StateDirectory);
        _waitingUpdate = new WaitingUpdateCommands(logger, options.StateDirectory);
        _updater.CloudManifestResolver = GetCloudReleaseAsync;
        _updater.ReportsEvents = !options.CliOnly;   // a command-line run ends before any report is sent
        _coordinator.CloudStatusSource = () => _status;
        // The updater depends on the coordinator, so the coordinator gets it from here - the one place that holds
        // both - and only then can a tray agent or the admin console ask the agent to update itself.
        _coordinator.SelfUpdater = _updater;
        _coordinator.ConfigRefresh = RefreshConfigAsync;
    }

    public string StatusFilePath => _statusFile.FilePath;
    public bool HasCredential => (_credential ?? _credentials.Load()) is not null;

    // =================================================================================================================
    // Background loop
    // =================================================================================================================

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.CliOnly) return;
        _coordinator.ScanCompleted += OnScanCompleted;
        _coordinator.InstallCompleted += OnInstallCompleted;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
            _updater.ProcessStartupMarker();
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await TickAsync(stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { _logger.LogError(ex, "Cloud sync iteration failed"); Backoff(ex.Message); }
                await Task.Delay(LoopInterval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { _logger.LogCritical(ex, "Cloud sync stopped unexpectedly"); }
        finally
        {
            _coordinator.ScanCompleted -= OnScanCompleted;
            _coordinator.InstallCompleted -= OnInstallCompleted;
            _client?.Dispose();
        }
    }

    /// <summary>
    /// The on-demand configuration pull behind the tray's "Check now": the coordinator calls it before a requested
    /// scan so the scan sees what an administrator has just published. It is the loop's own poll, run early; it is
    /// skipped while the loop is polling at that very moment, while the service is backing off after a failure, and
    /// when the device is not enrolled.
    /// </summary>
    private async Task RefreshConfigAsync(CancellationToken ct)
    {
        var settings = _settings.Current;
        if (_options.CliOnly || !settings.CloudConfigured || !settings.CloudConfigEnabled) return;
        if (DateTimeOffset.UtcNow < _retryAfterUtc)
        {
            _logger.LogDebug("Not pulling the organization configuration on request: backing off until {Until}", _retryAfterUtc);
            return;
        }
        if (!await _pollLock.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            if (!await EnsureEnrolledAsync(settings, ct).ConfigureAwait(false)) return;
            _logger.LogInformation("Pulling the organization configuration on request, ahead of the scan");
            await PollConfigAsync(settings, ct).ConfigureAwait(false);
        }
        finally { _pollLock.Release(); }
    }

    private void OnScanCompleted() => _reportRequested = true;
    private void OnInstallCompleted(PendingUpdate update, bool success) => _reportRequested = true;

    private async Task TickAsync(CancellationToken ct)
    {
        var settings = _settings.Current;
        var now = DateTimeOffset.UtcNow;
        if (_updater.SettleLastAttempt())
        {
            // An installer that gave up without stopping this service: say so now, and let the check below set the next attempt.
            _reportRequested = true;
            _nextAgentCheckUtc = DateTimeOffset.MinValue;
        }
        CollectEvents(settings);

        if (settings.CloudConfigured)
        {
            _loggedDisabled = false;
            await _pollLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (now >= _retryAfterUtc && await EnsureEnrolledAsync(settings, ct).ConfigureAwait(false)
                    && settings.CloudConfigEnabled && now >= _nextConfigUtc)
                    settings = await PollConfigAsync(settings, ct).ConfigureAwait(false);
            }
            finally { _pollLock.Release(); }
        }
        else if (!_loggedDisabled)
        {
            _loggedDisabled = true;
            _logger.LogInformation("Cloud sync is idle: CloudServerUrl/CloudOrganizationId are not configured");
        }

        await RunWaitingUpdateCommandAsync(ct).ConfigureAwait(false);

        // After the configuration poll (it may pin AgentTargetVersion) and before the report: the first scan waits for
        // this check, so a device that is behind updates the agent before it looks for application updates.
        await CheckAgentUpdateIfDueAsync(settings, ct).ConfigureAwait(false);

        if (settings.CloudConfigured && settings.CloudReportingEnabled && (_reportRequested || DateTimeOffset.UtcNow >= _nextReportUtc))
        {
            await _pollLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (DateTimeOffset.UtcNow >= _retryAfterUtc && await EnsureEnrolledAsync(settings, ct).ConfigureAwait(false))
                    await SendReportAsync(settings, "scheduled", ct).ConfigureAwait(false);
            }
            finally { _pollLock.Release(); }
        }
    }

    /// <summary>How soon a scheduled agent update check is tried again when an application install stood in its way.</summary>
    private static readonly TimeSpan AgentCheckRetryAfterBlocked = TimeSpan.FromMinutes(5);
    /// <summary>How soon the first check after the start is tried again when it could not read the feed.</summary>
    private static readonly TimeSpan AgentCheckRetryAtStart = TimeSpan.FromMinutes(1);
    /// <summary>How soon any other check that could not read the feed, or could not download the release, is tried again.</summary>
    private static readonly TimeSpan AgentCheckRetryAfterFailure = TimeSpan.FromMinutes(30);

    /// <summary>
    /// When a check that ended in <paramref name="action"/> is tried again, if sooner than the regular interval (null
    /// = the interval). The first check after a boot often runs before the network is up and cannot read the feed;
    /// until it succeeds, scans and installs are held (<see cref="UpdateCoordinator.FirstAgentCheckPending"/>), so it is
    /// tried again every minute, and a failure later in the day does not leave the device behind for a full interval.
    /// </summary>
    public static TimeSpan? AgentCheckRetry(AgentUpdateAction action, bool hasManifest, bool firstCheckPending) => action switch
    {
        AgentUpdateAction.Blocked when hasManifest => AgentCheckRetryAfterBlocked,
        AgentUpdateAction.NoManifest when firstCheckPending => AgentCheckRetryAtStart,
        AgentUpdateAction.NoManifest or AgentUpdateAction.Failed => AgentCheckRetryAfterFailure,
        _ => null,
    };

    /// <summary>A first check that could not read the feed does not release the scans and installs held for it.</summary>
    public static bool SettlesFirstAgentCheck(AgentUpdateAction action, bool firstCheckPending) =>
        !(firstCheckPending && action == AgentUpdateAction.NoManifest);

    /// <summary>
    /// The scheduled agent update check. Never during a scan: it waits for the next tick instead of holding up the
    /// configuration polls (the updater would wait for the scan itself). An install that kept the agent from replacing
    /// itself, or a feed that could not be read, gets it tried again sooner than at the next interval (see
    /// <see cref="AgentCheckRetry"/>).
    /// </summary>
    private async Task CheckAgentUpdateIfDueAsync(AgentSettings settings, CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow < _nextAgentCheckUtc) return;
        if (!settings.AgentAutoUpdate)
        {
            _nextAgentCheckUtc = DateTimeOffset.UtcNow + TimeSpan.FromHours(Math.Clamp(settings.AgentUpdateCheckIntervalHours, 1, 720));
            _logger.LogDebug("Agent self-update is disabled (AgentAutoUpdate=0)");
            _coordinator.AgentUpdateCheckSettled();
            return;
        }
        if (_coordinator.ScanInProgress)
        {
            _logger.LogDebug("Agent update check postponed: a scan is running");
            return;
        }

        _nextAgentCheckUtc = DateTimeOffset.UtcNow + TimeSpan.FromHours(Math.Clamp(settings.AgentUpdateCheckIntervalHours, 1, 720));
        var firstCheckPending = _coordinator.FirstAgentCheckPending;
        var settled = true;
        try
        {
            var outcome = await _updater.UpdateScheduledAsync(ct).ConfigureAwait(false);
            settled = SettlesFirstAgentCheck(outcome.Action, firstCheckPending);
            // A release that failed here is due again before the next regular check; that one still finds a newer release in time.
            if (outcome.NotBeforeUtc is { } notBefore && notBefore < _nextAgentCheckUtc) _nextAgentCheckUtc = notBefore;
            if (AgentCheckRetry(outcome.Action, outcome.Manifest is not null, firstCheckPending) is { } retry)
            {
                _nextAgentCheckUtc = DateTimeOffset.UtcNow + retry;
                _logger.LogInformation("Agent update{Version} will be tried again at {Time}{Held}: {Reason}",
                    outcome.Manifest is { } m ? " to " + m.Version : " check", _nextAgentCheckUtc.ToLocalTime().ToString("t"),
                    settled ? "" : "; application scans and installs wait for it", outcome.Reason);
            }
        }
        finally { if (settled) _coordinator.AgentUpdateCheckSettled(); }
    }

    // =================================================================================================================
    // Enrollment
    // =================================================================================================================

    /// <summary>Ensures a usable device credential and HTTP client; enrolls when the credential is missing or stale.</summary>
    private async Task<bool> EnsureEnrolledAsync(AgentSettings settings, CancellationToken ct)
    {
        _credential ??= _credentials.Load();
        var organizationId = Guid.Parse(settings.CloudOrganizationId);
        var reason =
            _forceEnroll ? "the server rejected the device credential" :
            _credential is null ? "no device credential is stored" :
            !SameUrl(_credential.ServerUrl, settings.CloudServerUrl) ? $"the server URL changed from {_credential.ServerUrl} to {settings.CloudServerUrl}" :
            _credential.OrganizationId != organizationId ? $"the organization changed from {_credential.OrganizationId} to {organizationId}" :
            null;

        if (reason is null)
        {
            EnsureClient(settings);
            return true;
        }
        return await EnrollAsync(settings, reason, ct).ConfigureAwait(false);
    }

    private async Task<bool> EnrollAsync(AgentSettings settings, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.CloudEnrollmentKey))
        {
            if (!_loggedMissingKey)
            {
                _loggedMissingKey = true;
                _logger.LogError("Cloud enrollment is needed ({Reason}) but CloudEnrollmentKey is empty; set it in the policy or preference key", reason);
                SaveStatus(s => s.LastError = "CloudEnrollmentKey is not configured");
            }
            Backoff("CloudEnrollmentKey is not configured");
            _forceEnroll = false;   // as below: the stored credential gets another chance after the wait
            return false;
        }
        _loggedMissingKey = false;

        EnsureClient(settings);
        var (tenantId, entraDeviceId) = DeviceIdentity.EntraJoinInfo;
        var request = new EnrollRequest
        {
            OrganizationId = Guid.Parse(settings.CloudOrganizationId),
            EnrollmentKey = settings.CloudEnrollmentKey,
            DeviceName = DeviceIdentity.DeviceName,
            MachineGuid = DeviceIdentity.MachineGuid,
            EntraTenantId = tenantId,
            EntraDeviceId = entraDeviceId,
            OsVersion = DeviceIdentity.OsVersion,
            AgentVersion = UpdateCoordinator.ServiceVersion,
        };
        _logger.LogInformation("Enrolling {Device} with {Url}{Route} (organization {Organization}, machine {MachineGuid}, Entra tenant {Tenant}, Entra device {EntraDevice}, agent {Agent}): {Reason}",
            request.DeviceName, settings.CloudServerUrl.TrimEnd('/'), CloudRoutes.Enroll, request.OrganizationId, request.MachineGuid,
            tenantId ?? "-", entraDeviceId ?? "-", request.AgentVersion, reason);
        try
        {
            var response = await _client!.EnrollAsync(request, ct).ConfigureAwait(false);
            _credential = new DeviceCredential
            {
                OrganizationId = request.OrganizationId,
                DeviceId = response.DeviceId,
                DeviceKey = response.DeviceKey,
                ServerUrl = settings.CloudServerUrl.TrimEnd('/'),
                OrganizationName = response.OrganizationName,
                EnrolledUtc = DateTimeOffset.UtcNow,
            };
            _credentials.Save(_credential);
            _forceEnroll = false;
            _failures = 0;
            _etag = null;
            _nextConfigUtc = DateTimeOffset.MinValue;
            _nextReportUtc = DateTimeOffset.MinValue;
            _logger.LogInformation("Enrolled as device {DeviceId} in organization '{Organization}' ({OrganizationId}); server config version {Version}",
                response.DeviceId, response.OrganizationName, request.OrganizationId, response.ConfigVersion ?? "-");
            SaveStatus(s =>
            {
                s.ServerUrl = _credential.ServerUrl;
                s.OrganizationName = response.OrganizationName;
                s.DeviceId = response.DeviceId;
                s.EnrolledUtc = _credential.EnrolledUtc;
                s.LastError = null;
            });
            // The tray shows the organization; tell connected agents straight away rather than at the next scan.
            await _coordinator.BroadcastStateAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Enrollment with {Url} failed", settings.CloudServerUrl);
            Backoff(ex.Message, (ex as CloudException)?.RetryAfter);
            // The stored credential stays, and is what the next attempt uses: the server may have turned it down for a while
            // only (an organization that was switched off and on again), while the enrollment key may have been replaced
            // for good. When the credential is turned down again, that leads back here.
            _forceEnroll = false;
            return false;
        }
    }

    private void EnsureClient(AgentSettings settings)
    {
        var url = settings.CloudServerUrl.TrimEnd('/');
        if (_client is not null && SameUrl(_clientUrl, url)) return;
        _client?.Dispose();
        _client = new CloudClient(_loggerFactory.CreateLogger<CloudClient>(), url, settings.ProxyUrl);
        _clientUrl = url;
        _logger.LogInformation("Cloud API client targeting {Url}{Proxy}", url, ProxyAddress.Parse(settings.ProxyUrl) is null ? "" : $" through proxy {ProxyAddress.Describe(settings.ProxyUrl)}");
    }

    private static bool SameUrl(string? a, string? b) =>
        string.Equals(a?.TrimEnd('/'), b?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    // =================================================================================================================
    // Configuration polling + commands
    // =================================================================================================================

    /// <summary>Polls the organization configuration; returns the settings as they are afterwards (reloaded when it changed).</summary>
    private async Task<AgentSettings> PollConfigAsync(AgentSettings settings, CancellationToken ct)
    {
        _etag ??= _cache.Load()?.ConfigVersion;
        var url = _credential!.ServerUrl + CloudRoutes.Config;
        try
        {
            _logger.LogInformation("Polling the organization configuration from {Url} (device {DeviceId}, known version {Version})", url, _credential.DeviceId, _etag ?? "none");
            var result = await _client!.GetConfigAsync(_credential, _etag, ct).ConfigureAwait(false);
            _failures = 0;
            if (result.NotModified)
            {
                _logger.LogInformation("Organization configuration unchanged (304 Not Modified, version {Version})", _etag ?? "-");
            }
            else if (result.Config is { } config)
            {
                var changed = !string.Equals(_etag, result.ETag, StringComparison.Ordinal);
                config.Settings.Normalize();
                _cache.Save(config);
                _etag = result.ETag ?? config.ConfigVersion;
                _logger.LogInformation("Organization configuration {Version} from '{Organization}' applied: {Globals} global value(s), {Apps} app(s), updated {Updated} by {By}",
                    config.ConfigVersion, config.OrganizationName, config.Settings.Global.Count, config.Settings.Apps.Count,
                    config.UpdatedUtc == default ? "-" : config.UpdatedUtc.ToString("u"), config.UpdatedBy ?? "-");
                settings = _settings.Reload();
                if (changed) _reportRequested = true;
                SaveStatus(s =>
                {
                    s.OrganizationName = config.OrganizationName;
                    s.LastConfigVersion = config.ConfigVersion;
                    s.LastConfigUtc = DateTimeOffset.UtcNow;
                    s.LastError = null;
                });
                await _coordinator.BroadcastStateAsync(ct).ConfigureAwait(false);
                if (config.PollIntervalSeconds > 0)
                {
                    var server = TimeSpan.FromSeconds(config.PollIntervalSeconds);
                    _serverPollInterval = server > MinServerPollInterval ? server : null;
                }
                await ProcessCommandsAsync(config.Commands, ct).ConfigureAwait(false);
            }
            _nextConfigUtc = DateTimeOffset.UtcNow + ConfigInterval(settings);
        }
        catch (CloudException ex) when (ex.IsUnauthorized)
        {
            _logger.LogWarning("The cloud API rejected the device credential ({Status}) when polling {Url}; the device will re-enroll", ex.Status, url);
            _forceEnroll = true;
            Backoff(ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Polling the organization configuration from {Url} failed", url);
            Backoff(ex.Message, (ex as CloudException)?.RetryAfter);
        }
        return settings;
    }

    private TimeSpan ConfigInterval(AgentSettings settings)
    {
        var configured = TimeSpan.FromMinutes(Math.Clamp(settings.CloudSyncIntervalMinutes, 1, 1440));
        return _serverPollInterval is { } server && server > configured ? server : configured;
    }

    /// <summary>Executes the commands an administrator queued for this device and remembers their ids for the next report.</summary>
    private async Task ProcessCommandsAsync(List<DeviceCommand> commands, CancellationToken ct)
    {
        foreach (var command in commands)
        {
            // Not acknowledged while it waits, so the console keeps showing it as pending and the server keeps sending it.
            if (_waitingUpdate.Current?.CommandId == command.CommandId)
            {
                _processedCommands.Add(command.CommandId);   // in case the service ended before it could
                continue;
            }
            // Kept before it counts as processed: a service that ends in between gets the command again, not a lost one.
            if (command.Kind == DeviceCommandKind.UpdateAgent && !_processedCommands.Contains(command.CommandId))
            {
                // Two clicks in the console are one update: the latest command, with its target version, is the one carried out.
                if (_waitingUpdate.Keep(new WaitingUpdateCommand
                    {
                        CommandId = command.CommandId, TargetVersion = command.Argument, IssuedBy = command.IssuedBy, ReceivedUtc = DateTimeOffset.UtcNow,
                    }) is { } superseded)
                {
                    _logger.LogInformation("Cloud command UpdateAgent ({CommandId}) is replaced by a newer one", superseded.CommandId);
                    _pendingAcks.Add([superseded.CommandId]);
                }
                _nextUpdateCommandTryUtc = DateTimeOffset.MinValue;
            }
            if (!_processedCommands.Add(command.CommandId))
            {
                // Done before, possibly by the service before its restart, and the server has no acknowledgement of it yet.
                if (!_pendingAcks.Contains(command.CommandId)) _pendingAcks.Add([command.CommandId]);
                continue;
            }
            _logger.LogInformation("Cloud command {Kind} ({CommandId}) issued {Issued} by {By}{Argument}", command.Kind, command.CommandId,
                command.IssuedUtc == default ? "-" : command.IssuedUtc.ToString("u"), command.IssuedBy ?? "-",
                string.IsNullOrWhiteSpace(command.Argument) ? "" : $", argument '{command.Argument}'");
            try
            {
                switch (command.Kind)
                {
                    case DeviceCommandKind.ScanNow:
                        _coordinator.RequestScan();
                        break;
                    case DeviceCommandKind.RepairPrerequisites:
                        _ = Task.Run(() => _coordinator.EnsurePrerequisitesAsync($"cloud command {command.CommandId}", force: true, CancellationToken.None), CancellationToken.None);
                        break;
                    case DeviceCommandKind.UpdateAgent:
                        continue;   // carried out by the loop (RunWaitingUpdateCommandAsync), and acknowledged then
                    case DeviceCommandKind.ReportNow:
                        _reportRequested = true;
                        break;
                    default:
                        _logger.LogWarning("Cloud command {Kind} is not understood by this agent version", command.Kind);
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Cloud command {Kind} ({CommandId}) failed", command.Kind, command.CommandId);
            }
            _pendingAcks.Add([command.CommandId]);
        }
        await Task.CompletedTask;
    }

    /// <summary>How long an "Update agent" command may be kept from starting before it is given up, counted from when the device got it.</summary>
    public static readonly TimeSpan UpdateCommandLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// Whether an "Update agent" command waits for another try: only while something on the device stands in its way (an
    /// install, another agent update), and only for <see cref="UpdateCommandLifetime"/>. Every other outcome ends it. Pure.
    /// </summary>
    public static bool KeepsWaiting(AgentUpdateAction action, DateTimeOffset receivedUtc, DateTimeOffset now) =>
        action == AgentUpdateAction.Blocked && now - receivedUtc < UpdateCommandLifetime;

    /// <summary>
    /// Why an "Update agent" command that ended with <paramref name="outcome"/> did not update the agent, for the event the
    /// console shows; null when it did, when the agent is current, or when the updater has reported the failure itself. Pure.
    /// </summary>
    public static string? UpdateCommandProblem(AgentUpdateOutcome outcome) => outcome.Action switch
    {
        AgentUpdateAction.Launched or AgentUpdateAction.WouldLaunch or AgentUpdateAction.UpToDate => null,
        AgentUpdateAction.Failed when outcome.FailureRecorded => null,
        AgentUpdateAction.Blocked => $"given up after {UpdateCommandLifetime.TotalHours:0} hours: {outcome.Reason}",
        _ => outcome.Reason,
    };

    /// <summary>
    /// Carries out the "Update agent" command that waits, if any. Like the scheduled check it never waits for a scan here, and
    /// one that is kept out is tried again a few minutes later, also by the service after a restart. It leaves the waiting
    /// list right before the installer starts: from then on it has been carried out, whatever becomes of the installer.
    /// </summary>
    public async Task RunWaitingUpdateCommandAsync(CancellationToken ct)
    {
        if (_waitingUpdate.Current is not { } command || DateTimeOffset.UtcNow < _nextUpdateCommandTryUtc || _coordinator.ScanInProgress) return;

        var outcome = await _updater.UpdateAsync($"cloud command {command.CommandId}", command.TargetVersion,
            installerStarting: () => _waitingUpdate.Remove(command.CommandId), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return;   // the service is stopping; the next one carries it out
        if (KeepsWaiting(outcome.Action, command.ReceivedUtc, DateTimeOffset.UtcNow))
        {
            _nextUpdateCommandTryUtc = DateTimeOffset.UtcNow + AgentCheckRetryAfterBlocked;
            _logger.LogInformation("Cloud command UpdateAgent ({CommandId}) waits and is tried again at {Time}: {Reason}",
                command.CommandId, _nextUpdateCommandTryUtc.ToLocalTime().ToString("t"), outcome.Reason);
            return;
        }

        _logger.LogInformation("Cloud command UpdateAgent ({CommandId}) ended: {Outcome}", command.CommandId, outcome);
        if (UpdateCommandProblem(outcome) is { } problem)
            _coordinator.RecordEvent(ReportedEventKind.AgentUpdated, null,
                $"The agent update asked for{(string.IsNullOrWhiteSpace(command.IssuedBy) ? "" : $" by {command.IssuedBy}")} was not carried out: {problem}",
                UpdateCoordinator.ServiceVersion, outcome.Manifest?.Version ?? command.TargetVersion);
        _waitingUpdate.Remove(command.CommandId);
        await _pollLock.WaitAsync(ct).ConfigureAwait(false);
        try { if (!_pendingAcks.Contains(command.CommandId)) _pendingAcks.Add([command.CommandId]); }
        finally { _pollLock.Release(); }
        _reportRequested = true;
    }

    // =================================================================================================================
    // Reporting
    // =================================================================================================================

    private async Task SendReportAsync(AgentSettings settings, string reason, CancellationToken ct)
    {
        _reportRequested = false;
        var url = _credential!.ServerUrl + CloudRoutes.Report;
        DeviceReport report;
        try { report = await BuildReportAsync(settings, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Building the device report failed");
            return;
        }

        try
        {
            _logger.LogInformation("Reporting to {Url} ({Reason}): {Apps} installed app(s), {Updates} tracked update(s), {Events} event(s), {Acks} command ack(s), config {Version}",
                url, reason, report.InstalledApps.Count, report.Updates.Count, report.Events.Count, report.AcknowledgedCommands.Count, report.ConfigVersionApplied ?? "-");
            var response = await _client!.ReportAsync(_credential, report, ct).ConfigureAwait(false);
            _failures = 0;
            _pendingAcks.Sent(report.AcknowledgedCommands.Count);
            _pendingEvents.Sent(report.Events.Count);
            if (_pendingEvents.Count > 0 || _pendingAcks.Count > 0) _reportRequested = true;   // the rest with the next one
            _nextReportUtc = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(Math.Clamp(settings.CloudSyncIntervalMinutes, 1, 1440));
            SaveStatus(s => { s.LastReportUtc = DateTimeOffset.UtcNow; s.LastError = null; });
            _logger.LogInformation("Report accepted={Accepted}, configChanged={Changed}, serverConfigVersion={Version}", response.Accepted, response.ConfigChanged, response.ConfigVersion ?? "-");
            if (response.ConfigChanged)
            {
                _logger.LogInformation("The server has a newer configuration ({Version}); polling it now", response.ConfigVersion ?? "-");
                _nextConfigUtc = DateTimeOffset.MinValue;
            }
        }
        catch (CloudException ex) when (ex.IsUnauthorized)
        {
            _logger.LogWarning("The cloud API rejected the device credential ({Status}) when reporting to {Url}; the device will re-enroll", ex.Status, url);
            _forceEnroll = true;
            Backoff(ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reporting to {Url} failed; {Events} event(s) are kept for the next report", url, _pendingEvents.Count);
            Backoff(ex.Message, (ex as CloudException)?.RetryAfter);
        }
    }

    /// <summary>
    /// Takes over the coordinator's events. Also done while nothing is reported, so they do not pile up there.
    /// </summary>
    private void CollectEvents(AgentSettings settings)
    {
        var dropped = _pendingEvents.Add(_coordinator.DrainEvents());
        if (dropped == 0) return;
        _logger.Log(settings.CloudConfigured && settings.CloudReportingEnabled ? LogLevel.Warning : LogLevel.Debug,
            "Dropped the {Dropped} oldest event(s): more than {Max} are waiting to be reported", dropped, MaxPendingEvents);
    }

    private async Task<DeviceReport> BuildReportAsync(AgentSettings settings, CancellationToken ct)
    {
        CollectEvents(settings);
        var installed = await DiscoverInstalledAppsAsync(settings, ct).ConfigureAwait(false);
        return new DeviceReport
        {
            ReportedUtc = DateTimeOffset.UtcNow,
            AgentVersion = UpdateCoordinator.ServiceVersion,
            OsVersion = DeviceIdentity.OsVersion,
            DeviceName = DeviceIdentity.DeviceName,
            LastLogonUser = _coordinator.LastLogonUser,
            LastScanUtc = _coordinator.LastScanUtc,
            ConfigVersionApplied = _cache.Load()?.ConfigVersion,
            Prerequisites = _coordinator.PrerequisiteStatus?.Clone(),
            InstalledApps = installed.Select(a => new ReportedApp
            {
                DisplayName = a.DisplayName,
                Version = a.Version,
                Publisher = a.Publisher,
                WingetId = a.WingetId,
                AvailableVersion = a.AvailableVersion,
                Context = a.Context,
                CatalogAppId = a.CatalogAppId,
                MonitoredAppId = a.ConfiguredAppId,
            }).ToList(),
            Updates = _coordinator.TrackedUpdates().Select(u => new ReportedUpdate
            {
                AppId = u.AppId,
                DisplayName = u.DisplayName,
                // Removed by the take-over and not installed again yet: no version, and the error says so.
                InstalledVersion = u.ReinstallOwed is not null && u.State != UpdateState.Installing ? null : u.InstalledVersion,
                AvailableVersion = u.AvailableVersion,
                State = u.State,
                Context = u.Context,
                Mandatory = u.Mandatory,
                DeadlineUtc = u.DeadlineUtc,
                DeferredUntilUtc = u.DeferredUntilUtc,
                DeferralCount = u.DeferralCount,
                FirstDetectedUtc = u.FirstDetectedUtc,
                InstalledAtUtc = u.InstalledAtUtc,
                LastError = OwedReinstalls.ReportedError(u),
            }).ToList(),
            Events = _pendingEvents.Next(),
            AcknowledgedCommands = _pendingAcks.Next(),
        };
    }

    /// <summary>
    /// The installed-app inventory takes a couple of seconds (it runs <c>winget list</c>), so it is computed once per
    /// scan and reused by every report in between.
    /// </summary>
    private async Task<IReadOnlyList<DiscoveredApp>> DiscoverInstalledAppsAsync(AgentSettings settings, CancellationToken ct)
    {
        var stamp = _coordinator.LastScanUtc;
        if (_discovered.Count > 0 && _discoveryStamp == stamp) return _discovered;
        var discovery = new InstalledAppDiscovery(_loggerFactory.CreateLogger<InstalledAppDiscovery>(), _scanner);
        IReadOnlyList<AppPolicy> catalog = settings.UseCatalog ? _catalog.GetCatalog(settings.CatalogPath) : Array.Empty<AppPolicy>();
        var userPackages = settings.WingetEnabled ? await CollectUserPackagesAsync(ct).ConfigureAwait(false) : null;
        // As LocalSystem, winget lists a provisioned MSIX bundle with the bundle's version; the inventory shows the package's.
        _discovered = await discovery.DiscoverAsync(settings.Apps, catalog, settings.WingetPath, settings.WingetEnabled, null, ct, userPackages,
            msixBundles: token => MsixBundleIndex.LoadAsync(_logger, token)).ConfigureAwait(false);
        _discoveryStamp = stamp;
        return _discovered;
    }

    /// <summary>
    /// Asks the tray agents for their user-scope winget packages so per-user installs reach the inventory with a
    /// package id. The wait is deliberately short: the report must go out even when a tray is busy, is older than the
    /// message or is not running at all, in which case that user's per-user installs simply have no winget row (the
    /// catalog can still supply an id) exactly as before.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<WingetRow>>?> CollectUserPackagesAsync(CancellationToken ct)
    {
        try
        {
            var lists = await _coordinator.CollectUserPackageListsAsync(UserPackageListTimeout, ct).ConfigureAwait(false);
            if (lists.Count == 0) return null;
            return lists.ToDictionary(
                kv => kv.Key,
                kv => (IReadOnlyList<WingetRow>)kv.Value
                    .Select(r => new WingetRow(r.Name ?? string.Empty, r.Id ?? string.Empty, r.Version ?? string.Empty, r.Available ?? string.Empty, r.Source ?? string.Empty))
                    .ToList(),
                StringComparer.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Collecting the user-scope package lists failed; the inventory falls back to the catalog for per-user installs");
            return null;
        }
    }

    // =================================================================================================================
    // Command-line entry points
    // =================================================================================================================

    /// <summary>Forces a fresh enrollment (<c>--cloud-enroll</c>). Returns false when it did not succeed.</summary>
    public async Task<bool> EnrollNowAsync(CancellationToken ct)
    {
        var settings = _settings.Reload();
        if (!settings.CloudConfigured)
        {
            _logger.LogError("Cannot enroll: CloudServerUrl and CloudOrganizationId must both be configured");
            return false;
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _credential = null;
            _forceEnroll = true;
            return await EnrollAsync(settings, "requested on the command line (--cloud-enroll)", ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Sends one report immediately (<c>--report-now</c>). Returns false when it did not succeed.</summary>
    public async Task<bool> ReportNowAsync(CancellationToken ct)
    {
        var settings = _settings.Reload();
        if (!settings.CloudConfigured)
        {
            _logger.LogError("Cannot report: CloudServerUrl and CloudOrganizationId must both be configured");
            return false;
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureEnrolledAsync(settings, ct).ConfigureAwait(false)) return false;
            var before = _status.LastReportUtc;
            await SendReportAsync(settings, "requested on the command line (--report-now)", ct).ConfigureAwait(false);
            return _status.LastReportUtc is { } after && after != before;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The cloud API's release mirror, used by the self-updater when AgentUpdateFeedUrl is "cloud". Null = the API offers no release for the channel.</summary>
    private async Task<Arkimentum.AppMonitor.Cloud.ReleaseManifest?> GetCloudReleaseAsync(string channel, CancellationToken ct)
    {
        var settings = _settings.Current;
        // The credential and the client are the loop's; an update a tray agent asks for comes from another thread.
        await _pollLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // While the loop backs off from a failed enrollment, asking for a release must not enroll in its place.
            var mayEnroll = DateTimeOffset.UtcNow >= _retryAfterUtc;
            if (!settings.CloudConfigured || (!mayEnroll && (_forceEnroll || (_credential ?? _credentials.Load()) is null))
                || !await EnsureEnrolledAsync(settings, ct).ConfigureAwait(false))
                throw new CloudException("the device is not enrolled with the cloud API, which holds the release mirror");
            _logger.LogInformation("Asking {Url}{Route} for the {Channel} agent release", _credential!.ServerUrl, CloudRoutes.Release, channel);
            var manifest = await _client!.GetReleaseAsync(_credential, channel, ct).ConfigureAwait(false);
            if (manifest is null) _logger.LogInformation("The cloud API does not mirror a {Channel} release", channel);
            else _logger.LogInformation("The cloud API offers agent {Version} ({Channel}) at {Url}", manifest.Version, manifest.Channel, manifest.PackageUrl);
            return manifest;
        }
        catch (CloudException ex) when (ex.IsUnauthorized)
        {
            _forceEnroll = true;   // as when the configuration poll is refused
            throw;
        }
        finally { _pollLock.Release(); }
    }

    // =================================================================================================================
    // helpers
    // =================================================================================================================

    /// <summary>
    /// How long to wait after <paramref name="failures"/> failures in a row: doubling from half a minute to an hour, and at
    /// least as long as the server asked for (also at most an hour).
    /// </summary>
    public static TimeSpan BackoffDelay(int failures, TimeSpan? serverWait)
    {
        var delay = TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, MinBackoff.TotalSeconds * Math.Pow(2, Math.Clamp(failures - 1, 0, 10))));
        if (serverWait is not { } wait || wait <= delay) return delay;
        return wait < MaxBackoff ? wait : MaxBackoff;
    }

    private void Backoff(string? error, TimeSpan? serverWait = null)
    {
        _failures++;
        var delay = BackoffDelay(_failures, serverWait);
        _retryAfterUtc = DateTimeOffset.UtcNow + delay;
        _logger.LogWarning("Cloud sync retry {Failures} in {Delay}", _failures, delay);
        SaveStatus(s => s.LastError = error);
    }

    private void SaveStatus(Action<CloudStatus> mutate)
    {
        mutate(_status);
        _statusFile.Save(_status);
    }
}
