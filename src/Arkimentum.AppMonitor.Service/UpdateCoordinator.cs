using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Inventory;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Native;
using Arkimentum.AppMonitor.Providers;
using Arkimentum.AppMonitor.Service.Policy;
using Arkimentum.AppMonitor.Service.State;
using Arkimentum.AppMonitor.Service.Update;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Service;

/// <summary>
/// The service brain: runs scans (system context itself, user context via the tray agents), keeps the tracked update
/// state, evaluates policy on a timer, executes installs and drives notifications/prompts through the pipe.
/// </summary>
public sealed class UpdateCoordinator : IAsyncDisposable
{
    private readonly ILogger<UpdateCoordinator> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly SettingsProvider _settings;
    private readonly StateStore _store;
    private readonly PipeServer _pipe;
    private readonly InstalledAppScanner _scanner;
    private readonly TrayLauncher _trayLauncher;

    /// <summary>Held by a scan, and by every agent update check or update (<see cref="ExclusiveOfScansAsync"/>): the two never overlap.</summary>
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly SemaphoreSlim _policyLock = new(1, 1);
    /// <summary>One install at a time; when one ends the waiting install with the highest priority goes next (overdue, then shortest).</summary>
    private readonly InstallTurnGate _installTurns = new();
    /// <summary>Phase and download progress of the running installs, laid over the tracked updates in every state message.</summary>
    private readonly InstallProgressFeed _progress = new();
    private readonly ConcurrentDictionary<string, (TaskCompletionSource<UserScanResultMessage?> Tcs, string ConnectionId)> _pendingUserScans = new();
    private readonly ConcurrentDictionary<string, (TaskCompletionSource<UserPackageListResultMessage> Tcs, string ConnectionId)> _pendingUserPackageLists = new();
    /// <summary>
    /// Last successful "winget list --scope user" per user SID, as reported by that user's tray agent. It is kept
    /// across collections so an inventory taken while a tray is busy (or briefly disconnected) still carries the
    /// per-user package ids instead of silently losing them.
    /// </summary>
    private readonly ConcurrentDictionary<string, IReadOnlyList<UserPackageRow>> _userPackageLists = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The user-context installs the service waits for; null as the result: the tray agent went away before it had one.</summary>
    private readonly ConcurrentDictionary<string, (TaskCompletionSource<InstallResult?> Tcs, string ConnectionId, string RequestId)> _pendingUserInstalls = new();
    /// <summary>
    /// Interrupted installs that a tray agent, back on a new connection, says it is still running
    /// (<see cref="UserInstallProgressMessage.StillRunningRequestId"/>), by update key. Its result settles them; until then a
    /// scan reads the device in the middle of the install and is not listened to.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string RequestId, string ConnectionId)> _userInstallsUnderway = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// The timeout of each user-context install the service is waiting for, by update key, so a hand-over to SYSTEM
    /// (<see cref="RequestSystemInstallMessage"/>) can push it out while the service itself installs for that tray.
    /// </summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _userInstallTimeouts = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The pending user-context installs that have already been handed to SYSTEM once (at most one hand-over each).</summary>
    private readonly ConcurrentDictionary<string, byte> _systemHandOvers = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The hand-overs whose SYSTEM install is still running; outlives the pending install when that timed out, so no second one starts meanwhile.</summary>
    private readonly ConcurrentDictionary<string, byte> _systemHandOversRunning = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (TaskCompletionSource<ProcessesClosedMessage> Tcs, string ConnectionId)> _pendingCloses = new();
    private readonly HashSet<string> _installsInFlight = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The installs in flight that have got past their waits and begun; only these keep the agent from replacing itself.</summary>
    private readonly RunningInstallers _runningInstallers = new();
    /// <summary>
    /// 1 when a blocked update gave up its turn to the installs queued with it (InstallAsync), or the tick held its
    /// close prompt back for them; the policy is then evaluated again the moment the last of those installs ends.
    /// </summary>
    private int _turnYielded;

    /// <summary>Since when the service has been awake without a break; a forced-close countdown from before that is void.</summary>
    private readonly ServiceHeartbeat _heartbeat = new(DateTimeOffset.UtcNow);
    private Timer? _heartbeatTimer;

    private ServiceState _state = new();
    private volatile bool _scanInProgress;
    private volatile bool _scanRequested;
    /// <summary>Set once <see cref="Initialize"/> has completed: only then is the state this instance holds the device's, to be saved at the end.</summary>
    private volatile bool _initialized;
    private int _disposed;

    public static readonly string ServiceVersion =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";

    private readonly Prerequisites.PrerequisiteManager _prerequisites;
    /// <summary>Keeps SYSTEM's winget downloader on the WingetDownloader setting; null when not wired (tests).</summary>
    private readonly WingetDownloaderController? _wingetDownloader;
    private Prerequisites.PrerequisiteStatus? _prerequisiteStatus;
    private int _prerequisiteRepairRunning;

    public static readonly bool IsRunningAsSystem = DetectSystem();

    private static bool DetectSystem()
    {
        try { using var id = System.Security.Principal.WindowsIdentity.GetCurrent(); return id.IsSystem; } catch { return false; }
    }

    public UpdateCoordinator(ILogger<UpdateCoordinator> logger, ILoggerFactory loggerFactory, SettingsProvider settings,
        StateStore store, PipeServer pipe, InstalledAppScanner scanner, TrayLauncher trayLauncher, Prerequisites.PrerequisiteManager prerequisites,
        WingetDownloaderController? wingetDownloader = null)
    {
        _wingetDownloader = wingetDownloader;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _settings = settings;
        _store = store;
        _pipe = pipe;
        _scanner = scanner;
        _trayLauncher = trayLauncher;
        _prerequisites = prerequisites;

        _pipe.MessageReceived += OnMessageAsync;
        _pipe.ClientConnected += OnClientConnectedAsync;
        _pipe.ClientDisconnected += OnClientDisconnectedAsync;
        _settings.Changed += OnSettingsChanged;
    }

    public bool ScanRequested => _scanRequested;
    public bool ScanInProgress => _scanInProgress;
    public DateTimeOffset? NextScanUtc { get => _state.NextScanUtc; set => _state.NextScanUtc = value; }
    public DateTimeOffset? LastScanUtc => _state.LastScanUtc;

    public void Initialize()
    {
        var s = _settings.Reload();
        _state = _store.Load(s);
        _startedUtc = DateTimeOffset.UtcNow;
        BackfillInstallHistory(s);
        ImpersonationGuard.EnableDebugPrivilege(_logger);
        _heartbeat.Beat(Clock());
        _heartbeatTimer = new Timer(_ => _heartbeat.Beat(Clock()), null, ServiceHeartbeat.Interval, ServiceHeartbeat.Interval);
        _pipe.Start();
        _initialized = true;
        _logger.LogInformation("{Product} service {Version} started (pid {Pid}, user {User})",
            AgentSettings.ProductName, ServiceVersion, Environment.ProcessId, Environment.UserName);
    }

    /// <summary>
    /// Once per device: rebuilds the install history from the service log files that are still on disk, so installs made
    /// before the history existed (1.1.27) show in the tray and the list does not start empty. A failure leaves the flag
    /// unset, so the next start tries again; it never stops the service from starting.
    /// </summary>
    private void BackfillInstallHistory(AgentSettings settings)
    {
        if (_state.InstallHistoryBackfilled) return;
        try
        {
            var files = Directory.Exists(settings.LogDirectory)
                ? Directory.GetFiles(settings.LogDirectory, "Arkimentum.AppMonitor.Service_*.log")
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
                : [];
            var appIds = settings.Apps
                .GroupBy(a => string.IsNullOrWhiteSpace(a.DisplayName) ? a.AppId : a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().AppId, StringComparer.OrdinalIgnoreCase);
            var found = InstallHistory.ParseServiceLog(files.SelectMany(ReadLinesShared),
                name => appIds.TryGetValue(name, out var id) ? id : null);

            _state.InstallHistory = InstallHistory.Merge(_state.InstallHistory, found);
            _state.InstallHistoryBackfilled = true;
            _store.Save(settings, _state);
            _logger.LogInformation("Install history rebuilt from {Files} service log file(s): {Count} install(s) found, {Kept} kept",
                files.Count, found.Count, _state.InstallHistory.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not rebuild the install history from the service log; it will be tried again at the next start");
        }
    }

    /// <summary>Reads a log file line by line while the logger may still be writing to it.</summary>
    private static IEnumerable<string> ReadLinesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line) yield return line;
    }

    /// <summary>
    /// Loads the persisted state without starting the named-pipe server, for command-line entry points
    /// (<c>--report-now</c>) that must not collide with the Windows service instance already serving the pipe. Read only:
    /// the state belongs to that instance, so it is not saved again when this one is disposed.
    /// </summary>
    public void LoadStateForCli() => _state = _store.Load(_settings.Reload(), readOnly: true);

    // =====================================================================================================================
    // Observation surface for the cloud sync service (additive; nothing else in the service uses these)
    // =====================================================================================================================

    private readonly ConcurrentQueue<ReportedEvent> _reportEvents = new();
    private const int MaxBufferedEvents = 500;

    /// <summary>Raised after every scan (successful or not) once the state has been merged and policies evaluated.</summary>
    public event Action? ScanCompleted;

    /// <summary>Raised after every install attempt with the tracked update and whether the install succeeded.</summary>
    public event Action<PendingUpdate, bool>? InstallCompleted;

    /// <summary>Clones of every tracked update, including the ones already installed (the report needs their outcome).</summary>
    public IReadOnlyList<PendingUpdate> TrackedUpdates() => _state.Updates.Values.Select(u => u.Clone()).ToList();

    /// <summary>
    /// The application whose install has begun (blocking applications closed, installer running, result being recorded),
    /// or null. The agent must not replace itself then. Updates that only wait - for their install turn, for Windows
    /// Installer - do not count; they cannot begin while the agent is being replaced (<see cref="RunningInstallers"/>).
    /// </summary>
    public string? RunningInstall => _runningInstallers.Running;

    /// <summary>The user of the most recently connected tray agent, else the interactive console session's user.</summary>
    public string? LastLogonUser
    {
        get
        {
            var tray = _pipe.Clients.Where(c => c.IsTray && c.UserName is not null).OrderByDescending(c => c.ConnectedUtc).FirstOrDefault();
            if (tray?.UserName is { } name) return name;
            try
            {
                var session = NativeMethods.EnumerateSessions()
                    .Where(s => s.IsInteractiveUser)
                    .OrderBy(s => s.State == NativeMethods.WTS_CONNECTSTATE_CLASS.WTSActive ? 0 : 1)
                    .FirstOrDefault();
                return session?.QualifiedUser;
            }
            catch { return null; }
        }
    }

    /// <summary>Appends an event to the in-memory buffer the cloud report drains. Never throws; the oldest entries are dropped.</summary>
    public void RecordEvent(ReportedEventKind kind, string? appId = null, string? message = null, string? fromVersion = null, string? toVersion = null)
    {
        _reportEvents.Enqueue(new ReportedEvent
        {
            OccurredUtc = DateTimeOffset.UtcNow,
            Kind = kind,
            AppId = appId,
            Message = message,
            FromVersion = fromVersion,
            ToVersion = toVersion,
        });
        while (_reportEvents.Count > MaxBufferedEvents) _reportEvents.TryDequeue(out _);
    }

    /// <summary>Removes and returns the buffered events (used when a report is built).</summary>
    public IReadOnlyList<ReportedEvent> DrainEvents()
    {
        var list = new List<ReportedEvent>();
        while (_reportEvents.TryDequeue(out var e)) list.Add(e);
        return list;
    }

    private void RaiseScanCompleted()
    {
        try { ScanCompleted?.Invoke(); } catch (Exception ex) { _logger.LogDebug(ex, "A ScanCompleted handler threw"); }
    }

    private void RaiseInstallCompleted(PendingUpdate update, bool success)
    {
        try { InstallCompleted?.Invoke(update.Clone(), success); } catch (Exception ex) { _logger.LogDebug(ex, "An InstallCompleted handler threw"); }
    }

    public void RequestScan() => _scanRequested = true;

    private string _lastAppFingerprint = string.Empty;
    private bool _settingsSeen;

    /// <summary>
    /// A configuration change that adds, removes, enables or disables applications triggers a scan right away, so an
    /// administrator does not have to wait for the next scheduled scan to see the effect.
    /// </summary>
    private void OnSettingsChanged(AgentSettings s)
    {
        var fingerprint = AppFingerprint(s);
        var changed = _settingsSeen && fingerprint != _lastAppFingerprint;
        _lastAppFingerprint = fingerprint;
        _settingsSeen = true;
        // A scan that is running compares the set it used with the current one when it ends (RunScanAsync).
        if (!changed || _scanInProgress) return;
        _logger.LogInformation("Monitored application set changed; scheduling a scan");
        RequestScan();
    }

    /// <summary>What a scan depends on: the enabled applications, and where and how each one is looked for. Pure.</summary>
    public static string AppFingerprint(AgentSettings s) =>
        string.Join("|", s.Apps.Where(a => a.Enabled).Select(a => $"{a.AppId}:{a.Source}:{a.Context}:{a.WingetId}:{a.VersionUrl}").OrderBy(x => x));

    // =====================================================================================================================
    // Scanning
    // =====================================================================================================================

    /// <summary>Runs one scan. False when it did not run: another scan, or an agent update check, holds the scan lock.</summary>
    public async Task<bool> RunScanAsync(string reason, CancellationToken ct)
    {
        ImpersonationGuard.RevertIfImpersonating(_logger, $"scan ({reason})");
        if (!await _scanLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            if (_agentUpdateActivity is { } activity) _logger.LogInformation("Scan ({Reason}) postponed: {Activity}", reason, activity);
            else _logger.LogDebug("Scan already running; ignoring request ({Reason})", reason);
            return false;
        }
        var sw = Stopwatch.StartNew();
        string? scannedApps = null;
        _scanInProgress = true;
        _scanRequested = false;
        try
        {
            // Tell the tray agents now, not after the configuration refresh below: that refresh alone can take up to
            // 20 seconds, and the agents show a progress banner for as long as a scan is reported as running.
            await BroadcastStateAsync(ct).ConfigureAwait(false);

            if (reason == "requested" && ConfigRefresh is { } refresh)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    await refresh(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning("Refreshing the organization configuration before the requested scan timed out; scanning with the cached configuration");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Refreshing the organization configuration before the requested scan failed; scanning with the cached configuration");
                }
            }
            var settings = _settings.Reload();
            scannedApps = AppFingerprint(settings);
            var now = Clock();
            _logger.LogInformation("Scan started ({Reason}); {Count} configured app(s)", reason, settings.Apps.Count);
            await BroadcastStateAsync(ct).ConfigureAwait(false);

            var apps = settings.Apps.Where(a => a.Enabled).ToList();
            var inventory = _scanner.Scan(includeMachine: true, includeUsers: true);
            _logger.LogDebug("Inventory: {Machine} machine-wide and {User} per-user entries", inventory.Count(i => i.Context == InstallContext.System), inventory.Count(i => i.Context == InstallContext.User));

            // Partition work by context
            var systemApps = new List<AppPolicy>();
            var userApps = new Dictionary<string, List<AppPolicy>>(StringComparer.OrdinalIgnoreCase); // sid -> apps
            var connectedSids = _pipe.Clients.Where(c => c.IsTray && c.UserSid is not null).Select(c => c.UserSid!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var userSidsInInventory = inventory.Where(i => i.Context == InstallContext.User).Select(i => i.UserSid!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var checkedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var app in apps)
            {
                var foundMachineWide = false;
                List<string> foundForSids = [];
                switch (app.Context)
                {
                    case InstallContext.System:
                        systemApps.Add(app);
                        break;
                    case InstallContext.User:
                        foreach (var sid in connectedSids) AddUserApp(userApps, sid, app);
                        break;
                    default: // Auto
                        var machineMatch = InstalledAppScanner.Match(app, inventory.Where(i => i.Context == InstallContext.System)).Count > 0;
                        var userMatches = userSidsInInventory
                            .Where(sid => InstalledAppScanner.Match(app, inventory.Where(i => i.Context == InstallContext.User && i.UserSid == sid)).Count > 0)
                            .ToList();
                        if (machineMatch) systemApps.Add(app);
                        foreach (var sid in userMatches.Where(s => connectedSids.Contains(s, StringComparer.OrdinalIgnoreCase))) AddUserApp(userApps, sid, app);
                        if (!machineMatch && userMatches.Count == 0)
                        {
                            // Not visible in the inventory (e.g. MSIX/winget-only knowledge): let both contexts look.
                            systemApps.Add(app);
                            foreach (var sid in connectedSids) AddUserApp(userApps, sid, app);
                        }
                        (foundMachineWide, foundForSids) = (machineMatch, userMatches);
                        break;
                }
                // The context the application is not in (any more) is not asked, but it is answered: what is still tracked there
                // from before it moved (a per-user copy replaced by a machine-wide one, a changed Context) goes with this scan.
                checkedKeys.UnionWith(PolicyEngine.RuledOutKeys(_state.Updates.Values, app, foundMachineWide, foundForSids, connectedSids));
            }

            var outcomes = new List<ScanOutcome>();

            // The system-context check and the user-context checks (one per signed-in user, run by that user's tray) run at
            // the same time and are merged once all of them are in. They share nothing but the two collections above,
            // which are only touched under lock (outcomes): each side reads its own winget scope in its own process.

            // --- system context (in-process)
            Func<Task>? systemScan = systemApps.Count == 0 ? null : async () =>
            {
                var options = ProviderOptions.From(settings);
                var providers = ProviderFactory.Create(_loggerFactory, options);
                List<UpdateCheckResult> results;
                try
                {
                    var checker = new UpdateChecker(_loggerFactory.CreateLogger<UpdateChecker>(), providers);
                    results = await checker.CheckAsync(systemApps, inventory, ExecutionContextInfo.System, options, ct).ConfigureAwait(false);
                }
                finally { providers.DisposeAll(); }
                lock (outcomes)
                {
                    foreach (var r in results)
                    {
                        var policy = systemApps.First(a => a.AppId.Equals(r.AppId, StringComparison.OrdinalIgnoreCase));
                        outcomes.Add(new ScanOutcome(r, policy, InstallContext.System, null));
                        // Only what was answered: a check that ended without a result says nothing about its application.
                        checkedKeys.Add(PendingUpdate.MakeKey(policy.AppId, InstallContext.System, null));
                    }
                }
            };

            // --- user context (delegated to tray agents, in parallel per user)
            var userScans = userApps.Select(kv => (Func<Task>)(async () =>
            {
                var (sid, list) = (kv.Key, kv.Value);
                var client = ClientFor(sid);
                if (client is null) return;
                var msg = new RunUserScanMessage
                {
                    Apps = list,
                    WingetEnabled = settings.WingetEnabled,
                    WebSourcesEnabled = settings.WebSourcesEnabled,
                    ProxyUrl = string.IsNullOrWhiteSpace(settings.ProxyUrl) ? null : settings.ProxyUrl,
                    WingetGlobalArgs = string.IsNullOrWhiteSpace(settings.WingetGlobalArgs) ? null : settings.WingetGlobalArgs,
                    WingetIncludeUnknown = settings.WingetIncludeUnknown,
                };
                var tcs = new TaskCompletionSource<UserScanResultMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingUserScans[msg.ScanId] = (tcs, client.ConnectionId);
                try
                {
                    _logger.LogInformation("Requesting user-context scan of {Count} app(s) from {Client}", list.Count, client);
                    if (!await _pipe.SendAsync(client, msg, ct).ConfigureAwait(false)) return;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromMinutes(10));
                    var reply = await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                    if (reply is null)
                    {
                        // Gone in the middle of its check: that says nothing about the user's applications, so what is tracked
                        // for them stays as it is, as after a timeout.
                        _logger.LogWarning("{Client} disconnected during its user-context scan; its applications keep what is known about them", client);
                        return;
                    }
                    var answered = PolicyEngine.AnsweredApps(list, reply.Results);
                    if (answered.Count < list.Count)
                        _logger.LogInformation("{Client} answered for {Count} of {Asked} app(s); the others keep what is known about them", client, answered.Count, list.Count);
                    lock (outcomes)
                    {
                        foreach (var (policy, reported) in answered)
                        {
                            var r = reported with { WingetId = WingetIdentity.KeepReported(reported.WingetId, policy.WingetId) };
                            if (r.WingetId is null && !string.IsNullOrWhiteSpace(reported.WingetId))
                                _logger.LogWarning("{App} ({User}): the reported winget id '{WingetId}' is not a package id; using the configured id(s)", policy.DisplayName, client,
                                    WingetProvider.Bound(reported.WingetId, 60));
                            outcomes.Add(new ScanOutcome(r, policy, InstallContext.User, sid));
                            checkedKeys.Add(PendingUpdate.MakeKey(policy.AppId, InstallContext.User, sid));
                            _logger.LogInformation("{App} ({User}): {Outcome}", policy.DisplayName, client,
                                r.Error is not null ? $"check failed - {r.Error}"
                                : !r.IsInstalled ? "not installed (User)"
                                : r.UpdateAvailable ? $"{r.InstalledVersion} -> {r.AvailableVersion} available ({r.Source.ToString().ToLowerInvariant()}, User)"
                                : $"{r.InstalledVersion} is up to date ({r.Source.ToString().ToLowerInvariant()}, User)");
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning("User-context scan for {Client} timed out", client);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One user's agent must not take the scan of the others down with it.
                    _logger.LogWarning(ex, "User-context scan for {Client} failed", client);
                }
                finally { _pendingUserScans.TryRemove(msg.ScanId, out _); }
            })).ToList();
            await RunScanContextsAsync(systemScan, userScans).ConfigureAwait(false);

            // --- merge
            MergeSummary summary;
            await _policyLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                CorrectMsixBundleVersions(outcomes);
                var prefetchedBefore = PrefetchedInstallers();
                // On a copy that then replaces the dictionary: other threads enumerate it without the lock (ServiceState.Updates).
                var tracked = new Dictionary<string, PendingUpdate>(_state.Updates, StringComparer.OrdinalIgnoreCase);
                // One MSIX package offered to SYSTEM and to its users is one update: the service's. Presence, icons and
                // errors below still count every outcome.
                var covered = PolicyEngine.CoveredBySystemUpdate(tracked, outcomes, now);
                foreach (var o in covered)
                    _logger.LogInformation("{App}: the update to {Version} for {User} is the MSIX package the service updates for all users; not installing it twice",
                        o.Policy.DisplayName, o.Result.AvailableVersion, o.UserSid);
                // Still being installed, by a tray agent the service has lost sight of or by the service on its behalf: whatever
                // this scan read of it, it read in the middle.
                var underway = tracked.Keys.Where(k => _userInstallsUnderway.ContainsKey(k) || _systemHandOversRunning.ContainsKey(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                checkedKeys.ExceptWith(underway);
                summary = PolicyEngine.Merge(tracked, outcomes.Where(o => !covered.Contains(o) && !underway.Contains(o.Key)).ToList(), checkedKeys, now);
                var pruned = PolicyEngine.PruneUnconfigured(tracked, apps);
                _state.Updates = tracked;
                if (pruned > 0)
                    _logger.LogInformation("Dropped {Count} tracked update(s) of applications that are no longer configured, enabled or valid", pruned);
                DeleteStalePrefetches(prefetchedBefore, now);
                RecordPresence(apps, outcomes, now);
                // History from before icons existed (or backfilled from the log) gets the icon this scan found for the app.
                if (InstallHistory.FillIconPaths(_state.InstallHistory, outcomes
                        .Where(o => o.Result.IconPath is not null)
                        .Select(o => (o.Result.AppId, o.Context, o.Context == InstallContext.User ? o.UserSid : null, o.Result.IconPath!)))
                    is { } withIcons)
                    _state.InstallHistory = withIcons;
                // An install that waited for its application to restart is finished (or over) once the merge says so.
                if (InstallHistory.EndAppRestarts(_state.InstallHistory, summary.AppRestartsEnded) is { } restarted)
                    _state.InstallHistory = restarted;
                foreach (var key in summary.AppRestartsEnded ?? [])
                    _logger.LogInformation("{Key}: no longer waiting for the application to restart to finish its update", key);
                foreach (var done in summary.InterruptedFinished ?? [])
                    _state.InstallHistory = InstallHistory.Append(_state.InstallHistory,
                        InstallHistory.Succeeded(done.Before, InstallResult.Ok() with { InstalledVersion = done.InstalledVersion }, now));
                _state.LastScanUtc = now;
                _state.NextScanUtc = now + settings.ScanInterval;
                _state.LastScanSummary = $"{summary.Added} new, {summary.Updated} updated, {summary.Resolved} resolved, {summary.Removed + pruned} removed";
                _store.Save(settings, _state);
            }
            finally { _policyLock.Release(); }

            var errors = outcomes.Where(o => o.Result.Error is not null).ToList();
            _logger.LogInformation("Scan finished in {Elapsed:F1}s: {Summary}; {Pending} pending update(s); {Errors} check error(s)",
                sw.Elapsed.TotalSeconds, _state.LastScanSummary, _state.Updates.Values.Count(u => u.IsActive), errors.Count);
            foreach (var e in errors) _logger.LogWarning("Check failed for {App} ({Context}): {Error}", e.Policy.AppId, e.Context, e.Result.Error);
            foreach (var done in summary.InterruptedFinished ?? [])
            {
                _logger.LogInformation("{App}: the interrupted install had finished; {Version} is installed (was {From})", done.Before.DisplayName, done.InstalledVersion, done.Before.InstalledVersion);
                RecordEvent(ReportedEventKind.InstallSucceeded, done.Before.AppId,
                    $"{done.Before.DisplayName} installed: found by the check after the tray agent went away during the install", done.Before.InstalledVersion, done.InstalledVersion);
            }
            foreach (var n in summary.NewUpdates)
            {
                _logger.LogInformation("New update: {App} {From} -> {To} ({Source}, {Context}{Mandatory}{Deadline})", n.DisplayName, n.InstalledVersion, n.AvailableVersion,
                    n.Source, n.Context, n.Mandatory ? ", mandatory" : "", n.DeadlineUtc is { } d ? $", deadline {d.ToLocalTime():g}" : "");
                RecordEvent(ReportedEventKind.UpdateDetected, n.AppId, $"{n.DisplayName} {n.AvailableVersion} available ({n.Source}, {n.Context})", n.InstalledVersion, n.AvailableVersion);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scan failed");
        }
        finally
        {
            _scanInProgress = false;
            _scanLock.Release();
        }

        // The application set changed while this scan ran with the one before: it is looked at again right away.
        if (scannedApps is not null && AppFingerprint(_settings.Current) != scannedApps)
        {
            _logger.LogInformation("Monitored application set changed during the scan; scheduling another one");
            RequestScan();
        }

        await BroadcastStateAsync(ct).ConfigureAwait(false);
        await EvaluatePoliciesAsync(ct).ConfigureAwait(false);
        RaiseScanCompleted();
        return true;
    }

    /// <summary>
    /// Starts the system-context check and every user-context check at once and waits until all of them are done:
    /// neither side waits for the other, the trays read their users' winget scope while the service reads the machine
    /// scope. A failure is rethrown once every check has finished.
    /// </summary>
    public static async Task RunScanContextsAsync(Func<Task>? systemScan, IReadOnlyList<Func<Task>> userScans)
    {
        var tasks = new List<Task>(userScans.Count + 1);
        if (systemScan is not null) tasks.Add(Task.Run(systemScan));
        tasks.AddRange(userScans.Select(scan => Task.Run(scan)));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks every connected tray agent for the packages <c>winget list --scope user</c> knows about in its session and
    /// returns them keyed by user SID. The service runs as LocalSystem, so it cannot produce this itself: its own
    /// user-scope listing only contains SYSTEM's packages, which is why per-user installs such as GitHub Desktop used
    /// to reach the inventory without a package id.
    /// <para>
    /// Answers that do not arrive within <paramref name="timeout"/> are simply absent: a tray that is busy, an agent
    /// that is older than this message (it logs the unknown discriminator and never replies) or one that disconnects
    /// midway must never hold up a report. The last successful listing of each user is cached and still returned in
    /// that case, so a transient miss does not make the package ids disappear from the next inventory.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<UserPackageRow>>> CollectUserPackageListsAsync(TimeSpan timeout, CancellationToken ct)
    {
        var wingetPath = _settings.Current.WingetPath;
        var sids = _pipe.Clients.Where(c => c.IsTray && c.UserSid is not null)
            .Select(c => c.UserSid!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var tasks = sids.Select(async sid =>
        {
            var client = ClientFor(sid);
            if (client is null) return;
            var msg = new RunUserPackageListMessage { WingetPath = string.IsNullOrWhiteSpace(wingetPath) ? null : wingetPath };
            var tcs = new TaskCompletionSource<UserPackageListResultMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingUserPackageLists[msg.ListId] = (tcs, client.ConnectionId);
            try
            {
                if (!await _pipe.SendAsync(client, msg, ct).ConfigureAwait(false)) return;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(timeout);
                var reply = await tcs.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                if (reply.Error is not null)
                {
                    _logger.LogInformation("{Client} could not list its user-scope packages: {Error}", client, reply.Error);
                    return;
                }
                _userPackageLists[sid] = reply.Rows;
                _logger.LogInformation("{Client} reported {Count} user-scope package(s)", client, reply.Rows.Count);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogInformation("{Client} did not report its user-scope packages within {Seconds:F0}s (a busy or older agent); continuing without it",
                    client, timeout.TotalSeconds);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Collecting the user-scope package list from {Client} failed", client);
            }
            finally { _pendingUserPackageLists.TryRemove(msg.ListId, out _); }
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return _userPackageLists.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Remembers, per configured application and context, whether this scan found it installed here. That is what the
    /// tray's "Monitored applications" list is built from: the configuration is fleet-wide, the list a user sees must
    /// be about their device. Entries for applications that are no longer configured (or no longer enabled) are
    /// dropped, and a failed check leaves the previous answer alone - a winget hiccup is not evidence of a removal.
    /// Called under <see cref="_policyLock"/>; the caller saves the state. The map is rebuilt and then swapped in
    /// rather than edited in place, because <see cref="BuildState"/> enumerates it from a pipe thread without the
    /// lock - a reader always sees one complete snapshot or the previous one, never a dictionary mid-edit.
    /// </summary>
    private void RecordPresence(IReadOnlyList<AppPolicy> enabledApps, IReadOnlyList<ScanOutcome> outcomes, DateTimeOffset now)
    {
        var next = new Dictionary<string, AppPresence>(_state.AppPresence, StringComparer.OrdinalIgnoreCase);
        foreach (var o in outcomes)
        {
            if (o.Result.Error is not null) continue;
            var key = AppPresence.MakeKey(o.Policy.AppId, o.Context, o.UserSid);
            next[key] = new AppPresence
            {
                AppId = o.Policy.AppId,
                DisplayName = string.IsNullOrWhiteSpace(o.Policy.DisplayName) ? o.Policy.AppId : o.Policy.DisplayName,
                Context = o.Context,
                UserSid = o.Context == InstallContext.User ? o.UserSid : null,
                Installed = o.Result.IsInstalled,
                InstalledVersion = o.Result.InstalledVersion,
                CheckedUtc = now,
            };
        }

        var configured = enabledApps.Select(a => a.AppId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stale in next.Where(kv => !configured.Contains(kv.Value.AppId)).Select(kv => kv.Key).ToList())
            next.Remove(stale);

        _state.AppPresence = next;
        _logger.LogDebug("Application presence: {Installed} of {Known} checked entries are installed on this device",
            next.Values.Count(p => p.Installed), next.Count);
    }

    /// <summary>
    /// Corrects what was recorded with a provisioned MSIX bundle's version before the scan could tell bundle from package
    /// (the 1.1.56 take-over of PowerShell 7.7 recorded 2026.1110.418.0 in its tracked update and its history entry): for
    /// every application the service's own check found as a bundle (<see cref="UpdateCheckResult.MsixBundleVersion"/>)
    /// with a known package version, that exact bundle version is replaced by the package's in the application's tracked
    /// updates and history entries. Idempotent: once replaced, the bundle version is no longer found. Called under
    /// <see cref="_policyLock"/>; the caller saves the state.
    /// </summary>
    private void CorrectMsixBundleVersions(IReadOnlyList<ScanOutcome> outcomes)
    {
        foreach (var o in outcomes)
        {
            if (o.Context != InstallContext.System || o.Result.Error is not null
                || o.Result.MsixBundleVersion is not { } bundle || o.Result.InstalledVersion is not { } package || string.IsNullOrWhiteSpace(package)) continue;
            foreach (var key in PolicyEngine.CorrectMsixBundleVersions(_state.Updates, o.Policy.AppId, bundle, package))
                _logger.LogInformation("{Key}: installed version corrected from {Bundle} (the provisioned MSIX bundle's) to {Package} (its package's)", key, bundle, package);
            if (InstallHistory.CorrectMsixBundleVersions(_state.InstallHistory, o.Policy.AppId, bundle, package) is { } history)
            {
                _state.InstallHistory = history.History;
                _logger.LogInformation("{App}: {Count} install history entr{Plural} corrected from {Bundle} (the provisioned MSIX bundle's version) to {Package} (its package's)",
                    o.Policy.AppId, history.Corrected, history.Corrected == 1 ? "y" : "ies", bundle, package);
            }
        }
    }

    private static void AddUserApp(Dictionary<string, List<AppPolicy>> map, string sid, AppPolicy app)
    {
        if (!map.TryGetValue(sid, out var list)) map[sid] = list = [];
        if (!list.Any(a => a.AppId.Equals(app.AppId, StringComparison.OrdinalIgnoreCase))) list.Add(app);
    }

    // =====================================================================================================================
    // Policy tick
    // =====================================================================================================================

    public async Task EvaluatePoliciesAsync(CancellationToken ct)
    {
        ImpersonationGuard.RevertIfImpersonating(_logger, "policy evaluation");
        // Nothing new starts while the agent replaces itself: the installer stops this service, and an application
        // install it interrupted would be lost. What is scheduled stays scheduled and runs after the restart. After the
        // start it also waits for the first agent update check, so a device that is behind updates the agent first.
        if (PolicyHoldReason() is { } held)
        {
            _logger.LogDebug("Policy evaluation held: {Reason}", held);
            return;
        }
        if (!await _policyLock.WaitAsync(0, ct).ConfigureAwait(false)) return;
        // With the version each is queued for: the update itself goes on changing with every scan.
        var toInstall = new List<(PendingUpdate Update, string? Version)>();
        var toPrompt = new List<(PendingUpdate Update, DateTimeOffset? LastNotified)>();
        var now = Clock();
        var awakeSince = _heartbeat.Beat(now);
        var changed = false;
        try
        {
            var settings = _settings.Current;
            // Close prompts wait until the whole tick has been looked at: one is only sent when no install is running
            // or about to start, see HoldPromptForTurn.
            var prompts = new List<(PendingUpdate Update, PolicyAction Action, List<string> Blocking, IReadOnlyList<BlockingProcessInfo> Details)>();
            var readyInstallQueued = false;

            foreach (var u in _state.Updates.Values.Where(u => u.IsActive).ToList())
            {
                // Also for an update that waits for its install turn: a clock set back has to be noticed before it catches up.
                if (PolicyEngine.ClearStaleForceClose(u, now)) changed = true;
                if (PolicyEngine.ClearLostCountdown(u, awakeSince))
                {
                    _logger.LogInformation("{App}: the device slept while the time to a forced close ran; the user is told again, with the whole grace period", u.DisplayName);
                    changed = true;
                }
                lock (_installsInFlight) { if (_installsInFlight.Contains(u.Key)) continue; }
                // The service still installs it for all users, for a tray agent that is gone (RequestSystemInstallMessage).
                if (_systemHandOversRunning.ContainsKey(u.Key)) continue;
                // A per-user update whose user has no tray agent (signed out, or the agent restarting) can neither be asked
                // about nor installed, and has no session to look for its processes in: it waits, tracked, for the agent.
                if (!TryGetProcessScope(u, out var sessionId))
                {
                    if (PolicyEngine.ClearForceCloseWhileAway(u, now)) changed = true;
                    continue;
                }
                var policy = settings.Apps.FirstOrDefault(a => a.AppId.Equals(u.AppId, StringComparison.OrdinalIgnoreCase));
                // The take-over setting decides whether a technology-mismatch hold applies (PendingUpdate.IsHeldAsTechnologyMismatch):
                // switched on in the configuration, the next turn runs the take-over, without waiting for a scan to copy it over.
                if (policy is not null && u.WingetReplaceOnMismatch != policy.WingetReplaceOnMismatch)
                {
                    u.WingetReplaceOnMismatch = policy.WingetReplaceOnMismatch;
                    changed = true;
                }
                var interval = PolicyEngine.NotificationIntervalFor(u, policy, settings);
                var mode = PolicyEngine.NotificationModeFor(policy, settings);

                // Detailed, because only the service (SYSTEM) can read the session and the elevation of a process the
                // tray agent cannot even open; the tray needs both to explain the list in the close-apps prompt.
                var details = ProcessHelper.GetRunningDetails(u.ProcessesToClose(), sessionId);
                var blocking = details.Select(d => d.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (!blocking.SequenceEqual(u.BlockingProcesses, StringComparer.OrdinalIgnoreCase)) { u.BlockingProcesses = [.. blocking]; changed = true; }
                if (!SameDetails(u.BlockingDetails, details)) { u.BlockingDetails = [.. details]; changed = true; }
                if (blocking.Count == 0 && u.State == UpdateState.WaitingForClose)
                {
                    // user closed the apps: proceed when the install was requested or is enforced, otherwise go back to Available
                    u.State = u.InstallRequested || u.IsPastDeadline(now) || u.AutoInstall || u.ForceCloseAtUtc is not null ? UpdateState.Scheduled : UpdateState.Available;
                    u.ForceCloseAtUtc = null;
                    changed = true;
                }

                var action = PolicyEngine.Decide(u, now, interval, blocking.Count > 0, mode);
                if (action.Kind == PolicyActionKind.None) continue;
                if (action.Kind is PolicyActionKind.Notify or PolicyActionKind.PromptClose && !TargetsFor(u).Any())
                {
                    _logger.LogTrace("Policy: {App} ({Context}) -> {Action}, but no tray agent is connected for it yet", u.DisplayName, u.Context, action.Kind);
                    continue;
                }
                _logger.LogDebug("Policy: {App} ({Context}) state={State} -> {Action}", u.DisplayName, u.Context, u.State, action.Kind);

                switch (action.Kind)
                {
                    case PolicyActionKind.Install:
                    case PolicyActionKind.ForceClose:
                        // A forced close is queued like any install: the processes are closed when its turn comes,
                        // right before the installer starts, never while other installs are still ahead of it.
                        toInstall.Add((u, u.AvailableVersion));
                        if (PolicyEngine.IsReadyToInstall(u, now, details)) readyInstallQueued = true;
                        break;
                    case PolicyActionKind.PromptClose:
                        // The installer is not on disk yet: the install turn downloads it first, while the application keeps
                        // running, and asks only then (PolicyEngine.ShouldPrefetchAtTurn). Not counted as ready: it only asks.
                        if (PolicyEngine.RoutesPromptToTurn(action, u, PrefetchReady(u, now)) && CanPrefetchFor(u))
                        {
                            _logger.LogDebug("Policy: {App} ({Context}) goes to its install turn to download the installer before asking to close {Processes}",
                                u.DisplayName, u.Context, string.Join(", ", blocking));
                            toInstall.Add((u, u.AvailableVersion));
                            break;
                        }
                        prompts.Add((u, action, blocking, details));
                        break;
                    case PolicyActionKind.Notify:
                        if (settings.NotificationsEnabled && await SendNotificationAsync(u, action.Notification, ct).ConfigureAwait(false))
                        {
                            u.LastNotifiedUtc = now;
                            // The user now knows about this update; Quiet mode will not raise it again by itself.
                            u.Announced = true;
                            u.Dismissed = false;
                            changed = true;
                        }
                        break;
                }
            }

            if (prompts.Count > 0)
            {
                // Asked now, the user would close the application and then wait - and maybe reopen it - while the
                // installs ahead of this one run. So the prompt waits for a tick with nothing ahead of it.
                var installAhead = readyInstallQueued || AnotherInstallReady(null, now);
                foreach (var (u, action, blocking, details) in prompts)
                {
                    if (PolicyEngine.HoldPromptForTurn(action, installAhead).Kind == PolicyActionKind.None)
                    {
                        _logger.LogDebug("Policy: {App} ({Context}) waits for the installs ahead of it before asking to close {Processes}",
                            u.DisplayName, u.Context, string.Join(", ", blocking));
                        Interlocked.Exchange(ref _turnYielded, 1); // re-evaluated as soon as those installs are done
                        continue;
                    }
                    PolicyEngine.MarkWaitingForClose(u, blocking, now, scheduleForcedClose: true, details);
                    toPrompt.Add((u, u.LastNotifiedUtc));
                    u.LastNotifiedUtc = now;
                    changed = true;
                }
            }

            if (changed) _store.Save(settings, _state);
        }
        finally { _policyLock.Release(); }

        // In turn order, and each queued for its turn right here rather than from its own task: the first one takes the
        // free turn at once, so it must be the one that ought to go first; the rest wait in the gate's order.
        var queuedAt = DateTimeOffset.UtcNow;
        var ordered = toInstall.Select((q, i) => (q.Update, q.Version, Order: (long)i, Priority: TurnPriorityOf(q.Update, queuedAt))).ToList();
        ordered.Sort((a, b) => InstallTurnGate.Compare(a.Priority, a.Order, b.Priority, b.Order));
        foreach (var (u, version, _, _) in ordered)
        {
            var key = u.Key;
            Task<IDisposable>? turn = null;
            _ = RunGuardedAsync(() => InstallAsync(u, version, turn!, ct), key, ct,
                admitted: () => turn = _installTurns.EnterAsync(() => TurnPriorityOf(Get(key) ?? u, DateTimeOffset.UtcNow), ct));
        }

        // Outside the policy lock, which a slow agent would otherwise hold up. The state goes first: a prompt's forced-close
        // time is announced from the state the agent has, not from the prompt alone.
        if (changed) await BroadcastStateAsync(ct).ConfigureAwait(false);
        foreach (var (u, lastNotified) in toPrompt)
        {
            // The user may have answered already (a deferral on the card) or closed the application.
            if (Get(u.Key) is not { State: UpdateState.WaitingForClose } waiting) continue;
            if (await SendPromptCloseAsync(waiting, ct).ConfigureAwait(false)) continue;
            // Nobody was reached, so nobody was notified, and no countdown was announced: the next tick asks again.
            await MutateAsync(u.Key, x =>
            {
                if (x.LastNotifiedUtc == now) x.LastNotifiedUtc = lastNotified;
                PolicyEngine.WithdrawUnannouncedCountdown(x, now);
            }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Where an update stands in the install queue: overdue first, then by how long its install usually takes here.</summary>
    private InstallTurnPriority TurnPriorityOf(PendingUpdate u, DateTimeOffset now) =>
        InstallTurnPriority.For(u, InstallHistory.ExpectedSeconds(_state.InstallHistory, u), now);

    /// <summary>Whether any update is queued for, or in, its install turn. An update's own state shows the result a little earlier.</summary>
    public bool InstallTurnsPending { get { lock (_installsInFlight) return _installsInFlight.Count > 0; } }

    /// <param name="admitted">Runs synchronously once <paramref name="key"/> is admitted (not already in flight), before the work starts.</param>
    private Task RunGuardedAsync(Func<Task> work, string key, CancellationToken ct, Action? admitted = null)
    {
        lock (_installsInFlight)
        {
            if (!_installsInFlight.Add(key)) return Task.CompletedTask;
        }
        admitted?.Invoke();
        return Task.Run(async () =>
        {
            // Installs and forced closes run here; a pool thread that is still impersonating a pipe client must not.
            ImpersonationGuard.RevertIfImpersonating(_logger, $"install task for {key}");
            try { await work().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogError(ex, "Install task for {Key} failed", key); }
            finally
            {
                bool drained;
                lock (_installsInFlight) { _installsInFlight.Remove(key); drained = _installsInFlight.Count == 0; }
                // An update that gave up its turn is waiting for exactly this moment; do not leave it (and its close
                // prompt) to the next policy tick, up to a minute away.
                if (drained && Interlocked.Exchange(ref _turnYielded, 0) == 1 && !ct.IsCancellationRequested)
                    _ = Task.Run(() => EvaluatePoliciesAsync(ct));
            }
        });
    }

    /// <summary>
    /// True when an install other than <paramref name="exceptKey"/> is running, or queued and able to start at its
    /// turn (<see cref="PolicyEngine.IsReadyToInstall"/>). A queued update that would only ask its user to close
    /// something does not count: two blocked updates must not wait for each other. Nor does a per-user update whose user
    /// has no tray agent: it cannot start before the agent is back.
    /// </summary>
    private bool AnotherInstallReady(string? exceptKey, DateTimeOffset now)
    {
        // An installer being downloaded ahead of its close prompt holds the install turn and asks as soon as it is on disk:
        // another prompt now would only have its user close an application and then wait for that download.
        if (_prefetching.Keys.Any(k => !string.Equals(k, exceptKey, StringComparison.OrdinalIgnoreCase))) return true;
        List<string> keys;
        lock (_installsInFlight) keys = _installsInFlight.Where(k => !string.Equals(k, exceptKey, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var k in keys)
        {
            if (Get(k) is not { } other) continue;
            if (other.State == UpdateState.Installing) return true;
            if (!TryGetProcessScope(other, out var sessionId)) continue;
            if (PolicyEngine.IsReadyToInstall(other, now, ProcessHelper.GetRunningDetails(other.ProcessesToClose(), sessionId))) return true;
        }
        return false;
    }

    // =====================================================================================================================
    // Install flows
    // =====================================================================================================================

    /// <summary>
    /// Closes what blocks <paramref name="u"/> when its turn has come and <see cref="PolicyEngine.MayServiceForceClose"/>
    /// allows it. After "Close apps and update" the tray has already closed everything in its own session, so what is
    /// left is terminated straight away, as far as it ran when the user chose that; deadline enforcement first asks the
    /// tray agents to close the windows gracefully. Returns false when something survived (the update has then been
    /// failed; see TerminateBlockingAsync).
    /// </summary>
    private async Task<bool> CloseBlockingAtTurnAsync(PendingUpdate u, int? sessionId, IReadOnlyList<BlockingProcessInfo> details, DateTimeOffset now, CancellationToken ct)
    {
        var userChose = PolicyEngine.CloseRequestCovers(u, now, details);
        _logger.LogWarning("{App}: closing {Processes} before the install ({Reason})", u.DisplayName, BlockingProcessInfo.Describe(details),
            userChose ? "the user chose Close apps and update" : "deadline enforcement");
        if (!userChose)
        {
            var still = details.Select(d => d.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            RecordEvent(ReportedEventKind.ForcedClose, u.AppId, $"Closing {string.Join(", ", still)} to install {u.DisplayName} {u.AvailableVersion}");
            // Ask the agents in the affected sessions to close gracefully first, then kill survivors ourselves.
            var targets = TargetsFor(u).ToList();
            var closeTasks = targets.Select(async c =>
            {
                // Path entries (executables an installer named) stay qualified, so the tray closes only those very files.
                var msg = new CloseProcessesMessage { UpdateKey = u.Key, ProcessNames = [.. ProcessSelector.Qualify(still, u.ProcessesToClose())], Force = true, GracefulWaitSeconds = 30 };
                var tcs = new TaskCompletionSource<ProcessesClosedMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingCloses[msg.MessageId] = (tcs, c.ConnectionId);
                try
                {
                    if (!await _pipe.SendAsync(c, msg, ct).ConfigureAwait(false)) return;
                    await tcs.Task.WaitAsync(TimeSpan.FromSeconds(75), ct).ConfigureAwait(false);
                }
                catch (TimeoutException) { }
                finally { _pendingCloses.TryRemove(msg.MessageId, out _); }
            });
            await Task.WhenAll(closeTasks).ConfigureAwait(false);
        }

        // Whatever the agents reported back, anything still alive is out of their reach (elevated, or in a session
        // they do not own). The service runs as SYSTEM, so it can end it - and must, or we prompt again forever.
        return await TerminateBlockingAsync(u, sessionId, userChose ? u.ForceCloseRequestedUtc : null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Terminates every remaining blocking process of <paramref name="u"/> (in <paramref name="sessionId"/>, or in
    /// every session when that is null), logging each one with pid, session and owner. Returns false - having already
    /// failed the update with a message naming what survived, why, and from which executable - when something could
    /// not be ended or came straight back, because prompting the user again for a process no one in their session can
    /// close is the loop this exists to break.
    /// </summary>
    /// <param name="requestedUtc">When the user chose "Close apps and update", if that is the licence: nothing started since is touched. Null for deadline enforcement.</param>
    private async Task<bool> TerminateBlockingAsync(PendingUpdate u, int? sessionId, DateTimeOffset? requestedUtc, CancellationToken ct)
    {
        // "Access is denied" from SYSTEM on a plain process means this thread is not SYSTEM right now.
        ImpersonationGuard.RevertIfImpersonating(_logger, $"forced close for {u.DisplayName}");
        IReadOnlyList<string> closable = u.ProcessesToClose();
        if (u.Context == InstallContext.User && u.InUseProcessPaths.Count > 0)
        {
            // What the user's own installer named was the user's then; it has to be so now, too (a path can be started by anyone).
            var configured = _settings.Current.Apps.FirstOrDefault(a => a.AppId.Equals(u.AppId, StringComparison.OrdinalIgnoreCase))?.ProcessNames ?? [];
            closable = UserProcessPaths.Closable(u, configured, OwnProcessPaths(u, u.InUseProcessPaths));
        }
        var outcome = await ProcessHelper.KillAsync(closable, sessionId, TimeSpan.FromSeconds(5), ct, requestedUtc).ConfigureAwait(false);
        if (outcome.Killed.Count == 0 && outcome.Cleared) return true;

        foreach (var p in outcome.Killed)
            _logger.LogWarning("Terminated {Process} to install {App}", p.Describe(), u.DisplayName);
        if (outcome.Killed.Count > 0)
            RecordEvent(ReportedEventKind.ForcedClose, u.AppId,
                $"Terminated {BlockingProcessInfo.Describe(outcome.Killed)} to install {u.DisplayName} {u.AvailableVersion}");

        if (outcome.Cleared) return true;

        // Each survivor carries the exception (with the Win32 code) that refused the kill and, where readable, the
        // executable behind it; a restarted one names the new pid. Both go into the log, the report and the failure.
        foreach (var p in outcome.Survivors)
            _logger.LogError("Could not close {Process} to install {App}", p.Describe(), u.DisplayName);
        foreach (var p in outcome.Restarted)
            _logger.LogError("{Process} started again while {App} was being installed", p.Describe(), u.DisplayName);

        await FailAtTurnAsync(u, ProcessHelper.DescribeFailure(outcome, u.DisplayName), ct).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// Fails <paramref name="u"/> at its turn, before any installer ran: the retry count, a history entry, a cloud event and
    /// the "failed" toast, as for an install that failed.
    /// </summary>
    private async Task FailAtTurnAsync(PendingUpdate u, string message, CancellationToken ct)
    {
        _logger.LogError("{App}: {Message}", u.DisplayName, message);
        var at = DateTimeOffset.UtcNow;
        await FinishAsync(u.Key, u, x => PolicyEngine.MarkFailed(x, message, at), x => InstallHistory.Failed(x, message, at), ct).ConfigureAwait(false);
        RecordEvent(ReportedEventKind.InstallFailed, u.AppId, message, u.InstalledVersion, u.AvailableVersion);
        if (_settings.Current.NotificationsEnabled && Get(u.Key) is { } failed)
        {
            // Told now; without the time the next policy tick would tell the user the same again.
            if (await SendNotificationAsync(failed, NotificationKind.Failed, ct).ConfigureAwait(false))
                await MutateAsync(u.Key, x => x.LastNotifiedUtc = DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        }
        RaiseInstallCompleted(Get(u.Key) ?? u, false);
    }

    /// <summary>
    /// Those of <paramref name="paths"/> that run in the session of a per-user update's user as that user's own, unelevated
    /// processes (<see cref="UserProcessPaths.Own"/>); none when the user has no tray agent.
    /// </summary>
    private IReadOnlyList<string> OwnProcessPaths(PendingUpdate u, IReadOnlyList<string> paths) =>
        ClientFor(u.UserSid) is { } client
            ? UserProcessPaths.Own(paths, client.UserName, path => ProcessHelper.GetRunningDetails([path], client.SessionId))
            : [];

    /// <summary>True when the two detail lists describe the same running instances, so state is not saved for nothing.</summary>
    private static bool SameDetails(IReadOnlyList<BlockingProcessInfo> a, IReadOnlyList<BlockingProcessInfo> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => pair.First.ProcessId == pair.Second.ProcessId
            && string.Equals(pair.First.ProcessName, pair.Second.ProcessName, StringComparison.OrdinalIgnoreCase)
            && pair.First.SessionId == pair.Second.SessionId);

    /// <summary>
    /// Installs one update (system context in-process, user context through the tray agent). Installs run one at a
    /// time, and everything that concerns the user's applications - the blocking check, the close prompt and any
    /// forced close - happens only once this update holds the install lock, right before its installer starts
    /// (<see cref="PolicyEngine.DecideAtTurn"/>). Checked any earlier, a queue of installs ("Update all") asked the
    /// user to close every application at once and then kept them waiting, and a forced close could end an
    /// application long before its install began. Waiting for the user never holds the lock: the update is parked in
    /// WaitingForClose, the others go ahead, and closing the application queues it again. Which queued install goes
    /// next is the <see cref="InstallTurnGate"/>'s order: overdue mandatory updates, then the shortest installs.
    /// </summary>
    /// <param name="version">The version the update offered when it was queued; its turn is for that one only (<see cref="ReadAtTurnAsync"/>).</param>
    /// <param name="turnWait">The wait for this update's install turn (<see cref="InstallTurnGate"/>), queued when the update was admitted.</param>
    private async Task InstallAsync(PendingUpdate snapshot, string? version, Task<IDisposable> turnWait, CancellationToken ct)
    {
        var attempt = new InstallAttempt(version);
        // However the attempt ends (finished, postponed, yielded, thrown), its progress is no longer shown.
        try { await InstallAtTurnAsync(snapshot, attempt, turnWait, ct).ConfigureAwait(false); }
        finally
        {
            if (attempt.Began) await ReleaseInterruptedInstallAsync(snapshot).ConfigureAwait(false);
            _runningInstallers.End(snapshot.PendingKey());
            _progress.End(snapshot.PendingKey());
        }
    }

    /// <summary>One attempt to install an update: the version it was queued for, and whether it has marked the update as installing.</summary>
    private sealed class InstallAttempt(string? version)
    {
        public string? Version { get; } = version;
        public bool Began { get; set; }
    }

    private static bool SameVersion(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A fresh copy of the update for its install turn, or null when there is nothing left for the turn to do: a scan, the
    /// user or a removal may have come in during any of the turn's waits. The update is gone, installed, deferred, or offers
    /// another version by now - which is a new thing, with checks, a prompt and a queue place of its own, so the policy is
    /// evaluated again as soon as the queue is empty. Asked after every wait, and last right before the decision to ask,
    /// close or install; that decision is made and carried out on this one copy. A countdown to a forced close that the
    /// device slept through is dropped here too (<see cref="PolicyEngine.ClearLostCountdown"/>).
    /// </summary>
    private async Task<PendingUpdate?> ReadAtTurnAsync(string key, InstallAttempt attempt, CancellationToken ct)
    {
        await _policyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = Clock();
            var awakeSince = _heartbeat.Beat(now);
            if (Get(key) is not { } u)
            {
                _logger.LogInformation("{Key}: no longer an update to install; its install turn ends here", key);
                return null;
            }
            if (u.State is UpdateState.Installing or UpdateState.Installed) return null;
            if (!SameVersion(u.AvailableVersion, attempt.Version))
            {
                _logger.LogInformation("{App}: queued for {Queued}, but {Version} is offered by now; not installing or closing anything for the old version", u.DisplayName, attempt.Version, u.AvailableVersion);
                Interlocked.Exchange(ref _turnYielded, 1);
                return null;
            }
            if (u.IsDeferred(now))
            {
                _logger.LogInformation("{App}: deferred while it waited for its install; not asking or installing now", u.DisplayName);
                return null;
            }
            if (PolicyEngine.ClearLostCountdown(u, awakeSince))
            {
                _logger.LogInformation("{App}: the device slept while the time to a forced close ran; the user is told again, with the whole grace period", u.DisplayName);
                _store.Save(_settings.Current, _state);
            }
            return u.Clone();
        }
        finally { _policyLock.Release(); }
    }

    /// <summary>
    /// Marks the update as installing and returns a copy of it, or null when the turn has nothing to install any more. When
    /// nothing was closed that includes another version (as in <see cref="ReadAtTurnAsync"/>). After a close
    /// (<paramref name="closed"/>) the version that is offered now is installed: the application is closed already, and
    /// leaving it at that would only have the user asked once more.
    /// </summary>
    private async Task<PendingUpdate?> BeginInstallAsync(string key, InstallAttempt attempt, bool closed, DateTimeOffset started, int? expected, string? requestId, CancellationToken ct)
    {
        PendingUpdate copy;
        await _policyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var u = Get(key);
            var changed = u is not null && !SameVersion(u.AvailableVersion, attempt.Version);
            if (u is null || u.State is UpdateState.Installing or UpdateState.Installed || (changed && !closed))
            {
                if (changed) Interlocked.Exchange(ref _turnYielded, 1);
                _logger.LogInformation("{Key}: {What} right before its install{Closed}; not installing", key,
                    u is null ? "no longer an update to install" : changed ? $"{u.AvailableVersion} is offered by now" : "already installed", closed ? ", after its application was closed" : "");
                return null;
            }
            PolicyEngine.MarkInstalling(u, started, expected, requestId);
            u.BlockingProcesses = [];
            u.BlockingDetails = [];
            attempt.Began = true;
            _userInstallsUnderway.TryRemove(key, out _);
            _store.Save(_settings.Current, _state);
            copy = u.Clone();
        }
        finally { _policyLock.Release(); }
        await BroadcastStateAsync(ct).ConfigureAwait(false);
        return copy;
    }

    /// <summary>
    /// The end of an attempt that never recorded a result (an exception on the way, the service stopping): an update still
    /// marked as installing goes back to the queue. Left like that nothing would touch it again until the next start, since
    /// neither a scan nor the policy tick changes an update that is being installed. Never throws.
    /// </summary>
    private async Task ReleaseInterruptedInstallAsync(PendingUpdate snapshot)
    {
        try
        {
            var key = snapshot.PendingKey();
            if (Get(key) is not { State: UpdateState.Installing }) return;
            _logger.LogWarning("{App}: the install attempt ended without a result; the update is available again", snapshot.DisplayName);
            await MutateAsync(key, x => PolicyEngine.ReleaseInterrupted(x, Clock()), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { _logger.LogError(ex, "{App}: could not release the interrupted install", snapshot.DisplayName); }
    }

    /// <summary>
    /// True when <paramref name="u"/> is a per-user update whose user has no connected tray agent: its turn ends here
    /// (<see cref="PolicyEngine.MarkUserAway"/>), and the policy tick picks it up again once the agent is back.
    /// </summary>
    private async Task<bool> PostponeWithoutAgentAsync(PendingUpdate u, CancellationToken ct)
    {
        if (TryGetProcessScope(u, out _)) return false;
        _logger.LogInformation("{App}: user {Sid} has no connected tray agent; the install waits until the user is back", u.DisplayName, u.UserSid);
        await MutateAsync(u.PendingKey(), PolicyEngine.MarkUserAway, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>What the agent's own update is doing while it replaces the agent (download included), or null.</summary>
    private string? AgentReplacementUnderway() => SelfUpdater?.ReplacementUnderway(DateTimeOffset.UtcNow);

    private async Task InstallAtTurnAsync(PendingUpdate snapshot, InstallAttempt attempt, Task<IDisposable> turnWait, CancellationToken ct)
    {
        var settings = _settings.Current;
        var key = snapshot.PendingKey();

        var turn = await turnWait.ConfigureAwait(false);
        InstallResult? result; // null: the user's tray agent went away before it had one
        DateTimeOffset? startedUtc = null;
        var reinstalling = false; // the application was missing before this attempt (PendingUpdate.ReinstallOwed)
        try
        {
            if (await ReadAtTurnAsync(key, attempt, ct).ConfigureAwait(false) is not { } u) return;
            // The agent began replacing itself while this update was queued: it stays queued for the restarted service
            // (the policy tick is held meanwhile, and resumes should the agent update fail).
            if (AgentReplacementUnderway() is { } replacing)
            {
                _logger.LogInformation("{App}: not installing now, {Reason}; it stays queued", u.DisplayName, replacing);
                return;
            }
            var policy = settings.Apps.FirstOrDefault(a => a.AppId.Equals(u.AppId, StringComparison.OrdinalIgnoreCase));
            if (policy is null)
            {
                // Removed, disabled or rejected by the configuration reader since the update was scheduled. Leaving
                // it scheduled would keep the tray at "Preparing updates" forever; the next scan would prune it too.
                _logger.LogWarning("{App}: no longer configured; dropping its scheduled install", u.DisplayName);
                await RemoveAsync(key, ct).ConfigureAwait(false);
                return;
            }

            // Nothing is checked, waited for, downloaded or closed for a per-user update whose user has no tray agent. The
            // same question comes back after every wait below, since the user may sign out meanwhile.
            if (await PostponeWithoutAgentAsync(u, ct).ConfigureAwait(false)) return;

            // First of all: would winget's package deliver the version it promises? A mislabeled one (VS Code 1.142.0 ran the
            // 1.141.2 installer) only reinstalls what is there, after a close prompt, and then fails as "still at".
            if (await HoldMislabeledPackageAsync(u, policy, settings, ct).ConfigureAwait(false)) return;

            // Before anything else at its turn - before a close prompt or a forced close - Windows Installer must be free:
            // while another installation runs (Windows Update, Intune), every MSI-based installer is refused with 1618.
            var installerWait = await WaitForWindowsInstallerAsync(u, ct).ConfigureAwait(false);
            if (!installerWait.Free) return;
            // The check and the wait may have taken minutes: a scan, a deferral or a removal may have come in meanwhile.
            u = await ReadAtTurnAsync(key, attempt, ct).ConfigureAwait(false);
            if (u is null) return;

            // An application of the update is running and the turn would ask the user to close it (or close it): the installer
            // is downloaded first, while the application keeps running, and the user is asked only once it is on disk - as
            // close to the install as possible. The install then finds the file in winget's download folder and does not
            // download again. A turn that yields to the installs ahead downloads nothing yet; it does so when it would ask.
            if (await PostponeWithoutAgentAsync(u, ct).ConfigureAwait(false) || !TryGetProcessScope(u, out var sessionId)) return;
            var runningNow = ProcessHelper.GetRunningDetails(u.ProcessesToClose(), sessionId);
            if (runningNow.Count > 0)
            {
                var lookedAt = Clock();
                var wouldDo = PolicyEngine.DecideAtTurn(u, lookedAt, runningNow, AnotherInstallReady(key, lookedAt));
                if (PolicyEngine.ShouldPrefetchAtTurn(u, wouldDo, true, PrefetchReady(u, lookedAt)) && CanPrefetchFor(u))
                {
                    if (!await PrefetchAtTurnAsync(u, policy, settings, runningNow, ct).ConfigureAwait(false)) return;
                    // The download may have taken minutes, and another installation may have taken Windows Installer since. An
                    // update deferred meanwhile keeps its download.
                    u = await ReadAtTurnAsync(key, attempt, ct).ConfigureAwait(false);
                    if (u is null) return;
                    if (!(await WaitForWindowsInstallerAsync(u, ct).ConfigureAwait(false)).Free) return;
                }
            }

            if (await PostponeWithoutAgentAsync(u, ct).ConfigureAwait(false) || !TryGetProcessScope(u, out sessionId)) return;

            // The waits are over and the install begins: from here until its result is recorded the agent does not replace
            // itself - unless it already began to, possibly during those waits, and then this update stays queued instead.
            if (!_runningInstallers.TryBegin(key, u.DisplayName, AgentReplacementUnderway, out var replacement))
            {
                _logger.LogInformation("{App}: not installing now, {Reason}; it stays queued", u.DisplayName, replacement);
                return;
            }

            // Its turn: re-check blocking processes right before the installer starts. For a machine-wide update this
            // looks across every interactive session (sessionId is null), which is why a pwsh running elevated or under
            // another user used to land here again and again: no tray agent can close either, so the prompt came
            // straight back. For a per-user update it is the user's own session, never null. Session 0 never counts
            // (ProcessHelper.IsBlocking).
            // Read again here, after the last wait and before anything is asked or closed: a scan may have dropped the update
            // or found a newer version, and nobody's application is closed for that. Decided and carried out on this copy: a
            // "Close apps and update" that comes in, or is withdrawn, in between must not turn a close limited to what ran at
            // the click into one of everything.
            u = await ReadAtTurnAsync(key, attempt, ct).ConfigureAwait(false);
            if (u is null) return;
            var now = Clock();
            var details = ProcessHelper.GetRunningDetails(u.ProcessesToClose(), sessionId);
            var blocking = details.Select(d => d.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var turnAction = PolicyEngine.DecideAtTurn(u, now, details, details.Count > 0 && AnotherInstallReady(key, now));
            // A close prompt the tick sent here to download first (PolicyEngine.RoutesPromptToTurn) for an update that does not
            // install by itself: its application was closed meanwhile, and the tick decides what follows, as it always has.
            if (turnAction == TurnAction.Install && !PolicyEngine.InstallsWhenUnblocked(u, now))
            {
                _logger.LogInformation("{App}: nothing of it runs any more and it does not install by itself; not installing now", u.DisplayName);
                return;
            }
            switch (turnAction)
            {
                case TurnAction.Yield:
                    // Stays queued (or available); the tick queues it again, and it asks once nothing is ahead of it.
                    Interlocked.Exchange(ref _turnYielded, 1);
                    _logger.LogInformation("{App}: {Processes} running; letting the other queued installs go first",
                        u.DisplayName, BlockingProcessInfo.Describe(details));
                    return;

                case TurnAction.StartedAgain:
                    // Asked again already, and what is in the way started after that answer as well: something restarts it.
                    var newer = CloseRequestScope.NotCovered(details, u.ForceCloseRequestedUtc ?? now);
                    await FailAtTurnAsync(u, ProcessHelper.DescribeFailure(new ProcessHelper.KillOutcome([], [], newer), u.DisplayName), ct).ConfigureAwait(false);
                    return;

                case TurnAction.PromptClose:
                    var enforce = u.IsPastDeadline(now) && u.ForceCloseAtDeadline;
                    if (PolicyEngine.HasForceCloseRequest(u, now))
                        _logger.LogInformation("{App}: {Processes} started after the user chose Close apps and update; not closing it for that, asking again",
                            u.DisplayName, BlockingProcessInfo.Describe(CloseRequestScope.NotCovered(details, u.ForceCloseRequestedUtc!.Value)));
                    _logger.LogInformation("{App}: waiting for the user to close {Processes}{Enforce}", u.DisplayName, BlockingProcessInfo.Describe(details),
                        enforce ? $" (forced close in {u.CloseGracePeriodMinutes} min)" : "");
                    PendingUpdate? asking = null;
                    await MutateAsync(key, x =>
                    {
                        if (x.State is UpdateState.Installing or UpdateState.Installed || !SameVersion(x.AvailableVersion, attempt.Version)) return;
                        PolicyEngine.MarkWaitingForClose(x, blocking, now, scheduleForcedClose: true, details);
                        asking = x.Clone();
                    }, ct).ConfigureAwait(false);
                    if (asking is null) return;
                    if (await SendPromptCloseAsync(asking, ct).ConfigureAwait(false))
                        await MutateAsync(key, x => x.LastNotifiedUtc = now, ct).ConfigureAwait(false);
                    // A countdown nobody was told of does not run; the next prompt begins one.
                    else await MutateAsync(key, x => PolicyEngine.WithdrawUnannouncedCountdown(x, now), ct).ConfigureAwait(false);
                    return;

                case TurnAction.CloseAndInstall:
                    if (!await CloseBlockingAtTurnAsync(u, sessionId, details, now, ct).ConfigureAwait(false)) return;
                    break;
            }

            // The clock starts here, after any wait for the user to close applications: that wait is not the install's.
            var started = DateTimeOffset.UtcNow;
            startedUtc = started;
            reinstalling = u.ReinstallOwed is not null;
            var expected = InstallHistory.ExpectedSeconds(_state.InstallHistory, u);
            var requestId = u.Context == InstallContext.User ? Guid.NewGuid().ToString("N") : null;
            _progress.Begin(key);
            u = await BeginInstallAsync(key, attempt, closed: turnAction == TurnAction.CloseAndInstall, started, expected, requestId, ct).ConfigureAwait(false);
            if (u is null) return;
            // From here on this is the update the result is recorded for, whatever became of the one the turn was queued with.
            snapshot = u;
            _logger.LogInformation("Installing {App} {From} -> {To} ({Source}, {Context}{User})", u.DisplayName, u.InstalledVersion, u.AvailableVersion, u.Source, u.Context,
                u.Context == InstallContext.User ? $" for {u.UserSid}" : "");
            if (expected is { } usual) _logger.LogDebug("{App}: installs of it have usually taken {Duration} here", u.DisplayName, InstallHistory.FormatDuration(TimeSpan.FromSeconds(usual)));
            // Whether the start of an install is announced is the app's NotifyInstalling choice (auto = progress chatter
            // that only Reminders shows, so Quiet leaves it to the tray window and the icon badge).
            if (settings.NotificationsEnabled && PolicyEngine.NotifyInstallingFor(policy, settings))
                await SendNotificationAsync(u, NotificationKind.Installing, ct).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(settings.InstallTimeoutMinutes + 5));

            if (u.Context == InstallContext.System)
            {
                // SYSTEM's winget downloads the way WingetDownloader says before it starts (a no-op once applied).
                if (u.Source == UpdateSource.Winget && _wingetDownloader is not null)
                    await _wingetDownloader.EnsureAppliedAsync(settings, ct).ConfigureAwait(false);
                var options = ProviderOptions.From(settings);
                options.ReinstallOwedChanged = owed => RecordReinstallOwedAsync(key, owed, ct);
                var providers = ProviderFactory.Create(_loggerFactory, options);
                var checker = new UpdateChecker(_loggerFactory.CreateLogger<UpdateChecker>(), providers);
                using var tracker = CreateProgressTracker(key, u, options);
                var progress = new LineProgress(line => { _logger.LogDebug("[{App}] {Line}", u.DisplayName, line); tracker.Report(line); });
                try { result = await checker.InstallAsync(policy, u, ExecutionContextInfo.System, progress, timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { result = InstallResult.Fail("Install timed out"); }
                catch (Exception ex) { result = InstallResult.Fail(ex.Message); _logger.LogError(ex, "Installer threw for {App}", u.DisplayName); }
                finally { providers.DisposeAll(); }
            }
            else
            {
                var client = ClientFor(u.UserSid);
                if (client is null)
                {
                    _logger.LogWarning("{App}: user {Sid} has no connected tray agent; install postponed", u.DisplayName, u.UserSid);
                    await MutateAsync(key, PolicyEngine.MarkUserAway, ct).ConfigureAwait(false);
                    return;
                }
                var tcs = new TaskCompletionSource<InstallResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingUserInstalls[key] = (tcs, client.ConnectionId, requestId!);
                _userInstallTimeouts[key] = timeout;
                try
                {
                    var msg = new RunUserInstallMessage
                    {
                        Update = u.Clone(),
                        TimeoutMinutes = settings.InstallTimeoutMinutes,
                        DetectDisplayNameRegex = policy.DetectDisplayNameRegex,
                        DetectPublisherRegex = policy.DetectPublisherRegex,
                        ProxyUrl = string.IsNullOrWhiteSpace(settings.ProxyUrl) ? null : settings.ProxyUrl,
                        WingetGlobalArgs = string.IsNullOrWhiteSpace(settings.WingetGlobalArgs) ? null : settings.WingetGlobalArgs,
                        WingetIncludeUnknown = settings.WingetIncludeUnknown,
                        RequestId = requestId,
                    };
                    // Not sent is not a failure either: the connection has just gone, and how much of it arrived is unknown.
                    if (!await _pipe.SendAsync(client, msg, ct).ConfigureAwait(false)) result = null;
                    else result = await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { result = InstallResult.Fail("Install timed out waiting for the user session"); }
                finally
                {
                    _pendingUserInstalls.TryRemove(key, out _);
                    _userInstallTimeouts.TryRemove(key, out _);
                    _systemHandOvers.TryRemove(key, out _);
                }
            }
        }
        finally { turn.Dispose(); }

        if (result is null)
        {
            if (await HoldInterruptedInstallAsync(key, snapshot, ct).ConfigureAwait(false)) return;
            result = InstallResult.Fail($"The tray agent disconnected during the install, {PolicyEngine.MaxInterruptions + 1} times in a row");
        }
        // This request is answered: a second result for it (one more after a reconnect) is not to be recorded again, whatever
        // state the first one leaves the update in.
        if (snapshot.UserInstallRequestId is not null)
            await MutateAsync(key, x => { if (x.UserInstallRequestId == snapshot.UserInstallRequestId) x.UserInstallRequestId = null; }, ct).ConfigureAwait(false);
        await RecordResultAsync(key, snapshot, result, startedUtc, reinstalling, settings, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The tray agent went away during the install of <paramref name="snapshot"/>: the user signed out, the agent crashed, or
    /// the connection broke. Held, not failed (<see cref="PolicyEngine.MarkInterrupted"/>); true is returned. When it has
    /// happened too often in a row (<see cref="PolicyEngine.HoldsForInterruption"/>), false, and the caller records a failure. An update that is no
    /// longer tracked (removed from the configuration meanwhile) has nothing left to hold or to fail: true.
    /// </summary>
    private async Task<bool> HoldInterruptedInstallAsync(string key, PendingUpdate snapshot, CancellationToken ct)
    {
        var at = Clock();
        var tooOften = false;
        await MutateAsync(key, x =>
        {
            if (tooOften = !PolicyEngine.HoldsForInterruption(x)) return;
            // The take-over may have removed the application by now; what is known about that stays, as of now.
            OwedReinstalls.RecordFailure(x, InstallResult.Fail("interrupted"), at);
            PolicyEngine.MarkInterrupted(x, "The connection to the user's tray agent was lost during the install; the next check shows whether it finished.", at);
        }, ct).ConfigureAwait(false);
        if (tooOften) return false;
        _logger.LogWarning("{App}: the tray agent of {Sid} went away during the install, which may have finished all the same; the next check for that user shows it (not counted as a failure)",
            snapshot.DisplayName, snapshot.UserSid);
        // Usually the check comes with the agent's next connection (OnClientConnectedAsync); it may be back already.
        if (ClientFor(snapshot.UserSid) is not null) RequestScan();
        return true;
    }

    /// <summary>Records how the install of <paramref name="snapshot"/> (the update as it was when it started) ended: installed, held for another attempt, or failed.</summary>
    /// <param name="startedUtc">When the installer started; null when that is no longer known.</param>
    /// <param name="reinstalling">The application was missing before this attempt (<see cref="PendingUpdate.ReinstallOwed"/>).</param>
    private async Task RecordResultAsync(string key, PendingUpdate snapshot, InstallResult result, DateTimeOffset? startedUtc, bool reinstalling, AgentSettings settings, CancellationToken ct)
    {
        // An installer downloaded ahead has done its part: winget took it (and renamed it, and removes it after a successful
        // install), or it selected another installer and the file is left over. Either way it is not ours to keep.
        await ReleasePrefetchAfterInstallAsync(key, result, ct).ConfigureAwait(false);

        // A partial upgrade (above the version before, below the target) is a success for the version it reached; the update
        // for the target stays pending. Only when the versions bear the provider's word out. An application that was missing
        // has no version before: any version below the target counts.
        var partial = result.Success && result.PartialUpgrade
                      && (InstallResult.IsPartialUpgrade(snapshot.InstalledVersion, result.InstalledVersion, snapshot.AvailableVersion)
                          || (reinstalling && !string.IsNullOrWhiteSpace(result.InstalledVersion) && !Versioning.VersionComparer.IsUnknown(result.InstalledVersion)
                              && Versioning.VersionComparer.Compare(result.InstalledVersion, snapshot.AvailableVersion) < 0));

        // Defence in depth: never record "installed" when the provider itself tells us the version did not move - unless
        // it says why the old version is still registered: a reboot, or an application restart (a running MSIX package).
        if (result.Success && !partial && !string.IsNullOrWhiteSpace(result.InstalledVersion) && !string.IsNullOrWhiteSpace(snapshot.AvailableVersion)
            && !Versioning.VersionComparer.IsUnknown(result.InstalledVersion)
            && Versioning.VersionComparer.Compare(result.InstalledVersion, snapshot.AvailableVersion) < 0 && !result.RebootRequired && !result.AppRestartPending)
        {
            result = InstallResult.Fail($"The installer reported success but {snapshot.DisplayName} is still at {result.InstalledVersion} (expected {snapshot.AvailableVersion}).", result.ExitCode);
        }

        var doneAt = DateTimeOffset.UtcNow;
        TimeSpan? took = startedUtc is { } began && doneAt >= began ? doneAt - began : null;
        var tookText = took is { } t ? $" in {InstallHistory.FormatDuration(t)}" : "";
        // Before the holds and the failure below, all of which keep it: the take-over left the application missing.
        if (!result.Success && (result.ReinstallOwed is not null || Get(key)?.ReinstallOwed is not null))
        {
            await MutateAsync(key, x => OwedReinstalls.RecordFailure(x, result, doneAt), ct).ConfigureAwait(false);
            _logger.LogWarning("{App} is not installed: it was removed for its update and is still to be installed again", snapshot.DisplayName);
        }
        else if (!result.Success && reinstalling)
        {
            // It is there after all, and the provider did nothing: no failure count, history entry, cloud event or toast.
            _logger.LogInformation("{App}: {Message}", snapshot.DisplayName, result.Message);
            await MutateAsync(key, x => OwedReinstalls.MarkFoundInstalled(x, result.InstalledVersion), ct).ConfigureAwait(false);
            return;
        }
        // A Windows Installer that has been busy at every attempt for a day is reported after all, through the failure below.
        if (!result.Success && result.InstallerBusy && Get(key) is { } refusedLong && !PolicyEngine.HoldsForInstaller(refusedLong, doneAt))
            result = result with { Message = LongBusyMessage(refusedLong, doneAt, LogWindowsInstallerHolders(refusedLong.DisplayName, ct)) };
        else if (!result.Success && result.InstallerBusy)
        {
            // Another installation held Windows Installer (MSI 1618) after all - one that started after the turn's look,
            // or a bootstrapper that only starts msiexec later. Nothing was installed and nothing is wrong with the update,
            // so it is not a failure: no failure count, history entry, cloud event or "failed" toast. Back to Available,
            // which also takes down the tray's "Installing" toast, and tried again in InstallerBusyRetryDelay.
            _logger.LogWarning("{App}: the installer was refused because another installation is in progress{Took}; trying again in about {Retry} min (not counted as a failure): {Message}",
                snapshot.DisplayName, took is { } refusedAfter ? $" (after {InstallHistory.FormatDuration(refusedAfter)})" : "",
                (int)PolicyEngine.InstallerBusyRetryDelay.TotalMinutes, result.Message);
            await MutateAsync(key, x => PolicyEngine.MarkInstallerBusy(x, doneAt), ct).ConfigureAwait(false);
            return;
        }
        if (!result.Success && result.NetworkUnavailable && Get(key) is { } offline && PolicyEngine.HoldsForNetwork(offline, doneAt))
        {
            // The download server could not be reached (a sleeping VM, a lost Wi-Fi): nothing was installed and nothing is
            // wrong with the update. Not a failure - no failure count, history entry, cloud event or "failed" toast; the reason
            // is the update's LastError, and it is tried again in NetworkRetryDelay. A network that stays away for long is
            // reported after all (PolicyEngine.HoldsForNetwork), through the failure below.
            _logger.LogWarning("{App}: the installer could not be downloaded{Took}; trying again in about {Retry} min (not counted as a failure): {Message}",
                snapshot.DisplayName, took is { } offlineAfter ? $" (after {InstallHistory.FormatDuration(offlineAfter)})" : "",
                (int)PolicyEngine.NetworkRetryDelay.TotalMinutes, result.Message);
            var reason = result.Message ?? "The network was unavailable, so the installer could not be downloaded.";
            await MutateAsync(key, x => PolicyEngine.MarkNetworkUnavailable(x, reason, doneAt), ct).ConfigureAwait(false);
            return;
        }
        if (!result.Success && result.ProcessesInUse is { Count: > 0 } inUse && Get(key) is { } refused && PolicyEngine.HoldsForProcessesInUse(refused))
        {
            // The installer would not run while processes used its files (Git for Windows and orphaned Git Bash tools).
            // Nothing was installed. Not a failure: the executables still running join the update's processes, so the next
            // turn asks for them to be closed (user sessions only), and the automatic install waits a little meanwhile.
            IReadOnlyList<string> paths = result.ProcessesInUsePaths ?? [];
            if (snapshot.Context == InstallContext.User && paths.Count > 0)
            {
                // Reported from the user's session: only that user's own running programs join what this update may close.
                var named = paths.Count;
                paths = OwnProcessPaths(snapshot, paths);
                if (paths.Count < named)
                    _logger.LogInformation("{App}: {Count} of {Named} executable(s) the installer named are not the user's own running, unelevated programs; they are left alone",
                        snapshot.DisplayName, named - paths.Count, named);
            }
            _logger.LogWarning("{App}: the installer refused to run while {Processes} used its files{Took}; {Next} (not counted as a failure)",
                snapshot.DisplayName, string.Join(", ", inUse), took is { } refusedAfter2 ? $" (after {InstallHistory.FormatDuration(refusedAfter2)})" : "",
                paths.Count > 0 ? $"asking for {string.Join(", ", paths)} to be closed before the next attempt"
                    : $"none of them runs in a user session any more; trying again in about {(int)PolicyEngine.ProcessesInUseRetryDelay.TotalMinutes} min");
            var reason = result.Message ?? $"The installer refused to run while {string.Join(", ", inUse)} used its files.";
            await MutateAsync(key, x => PolicyEngine.MarkProcessesInUse(x, paths, reason, doneAt), ct).ConfigureAwait(false);
            return;
        }
        if (!result.Success && result.TechnologyMismatch)
        {
            // winget refused the version for its installer type and the take-over is off: nothing was installed, and every
            // further attempt would be refused alike. Held for that version, not a failure: no failure count, history entry,
            // cloud event or toast; the reason is the update's LastError for the tray's card and the device report.
            _logger.LogWarning("{App}: winget refused {Version} because its installer type differs from the installed copy's; held until a newer version, the take-over (WingetReplaceOnMismatch) or an explicit install (not counted as a failure): {Message}",
                snapshot.DisplayName, snapshot.AvailableVersion, result.Message);
            var reason = result.Message ?? $"winget refused {snapshot.AvailableVersion} because its installer type differs from the installed copy's.";
            await MutateAsync(key, x => PolicyEngine.MarkTechnologyMismatch(x, reason, doneAt), ct).ConfigureAwait(false);
            return;
        }
        if (partial)
        {
            // The version winget reached is installed: history entry, cloud event and "installed" toast say so ("7.6.9.0 ->
            // 7.6.10.0"). The update for the target stays pending, with no post-install grace (PolicyEngine.MarkPartiallyInstalled).
            var reached = result.InstalledVersion!;
            // The backfill (InstallHistory.ParseServiceLog) reads the version from this line up to the first space or colon.
            _logger.LogInformation("Installed {App} {Version}{Took}: {Message}", snapshot.DisplayName, reached, tookText, result.Message ?? "ok");
            var entry = await FinishAsync(key, snapshot, x => PolicyEngine.MarkPartiallyInstalled(x, result, doneAt), x => InstallHistory.Succeeded(x, result, doneAt), ct).ConfigureAwait(false);
            RecordEvent(ReportedEventKind.InstallSucceeded, snapshot.AppId,
                InstallSucceededEventText(snapshot.DisplayName, result, took, snapshot.AvailableVersion), entry.FromVersion, reached);
            if (settings.NotificationsEnabled && settings.ShowInstalledNotifications && Get(key) is { } done)
                await SendNotificationAsync(done, NotificationKind.Installed, ct, InstalledNotificationNote(done, result, reinstalling)).ConfigureAwait(false);
            RaiseInstallCompleted(Get(key) ?? snapshot, true);
            return;
        }
        if (result.Success && result.NothingInstalled)
        {
            // Nothing ran, so there is no install to show: no history entry, no cloud event, no "installed" toast. The
            // update is settled all the same, and PolicyEngine.Merge keeps a scan that still offers it from starting over.
            _logger.LogInformation("Nothing to install for {App}: {Version} is already installed (the scan read {Scanned}, target {Target}); not recorded as an install",
                snapshot.DisplayName, result.InstalledVersion ?? "the target version", snapshot.InstalledVersion, snapshot.AvailableVersion);
            await MutateAsync(key, x => PolicyEngine.MarkInstalled(x, result, doneAt), ct).ConfigureAwait(false);
        }
        else if (result.Success)
        {
            // The version the install put there: what the provider read back, except while the application has to be
            // restarted to finish it - then the old version is still registered and the target is what was installed.
            var installedVersion = result.AppRestartPending ? snapshot.AvailableVersion : result.InstalledVersion ?? snapshot.AvailableVersion;
            // The backfill (InstallHistory.ParseServiceLog) reads the version from this line up to the first space or colon.
            _logger.LogInformation("Installed {App} {Version}{Reboot}{Took}: {Message}", snapshot.DisplayName, installedVersion,
                result.RebootRequired ? " (reboot required)" : result.AppRestartPending ? " (finishes when the application next starts)" : "", tookText, result.Message ?? "ok");
            var entry = await FinishAsync(key, snapshot, x => PolicyEngine.MarkInstalled(x, result, doneAt), x => InstallHistory.Succeeded(x, result, doneAt), ct).ConfigureAwait(false);
            // The history entry was taken before MarkInstalled overwrote the installed version, so it still has the old one.
            RecordEvent(ReportedEventKind.InstallSucceeded, snapshot.AppId,
                InstallSucceededEventText(snapshot.DisplayName, result, took, snapshot.AvailableVersion), entry.FromVersion, installedVersion);
            if (settings.NotificationsEnabled && settings.ShowInstalledNotifications && Get(key) is { } done)
                await SendNotificationAsync(done, NotificationKind.Installed, ct, InstalledNotificationNote(done, result, reinstalling)).ConfigureAwait(false);
            // The take-over provisioned an MSIX package for all users: the signed-in users get it now, not at their next sign-in.
            if (snapshot.Context == InstallContext.System && result.ProvisionedPackageFamilyName is { } family)
                await RequestPackageRegistrationAsync(snapshot, family, installedVersion, ct).ConfigureAwait(false);
        }
        else
        {
            // Format kept for the backfill: "Install of {App} failed (exit {Code}): {Message}" (the duration goes after the message).
            _logger.LogError("Install of {App} failed (exit {Code}): {Message}{Took}", snapshot.DisplayName, result.ExitCode, result.Message,
                took is { } failedAfter ? $" (after {InstallHistory.FormatDuration(failedAfter)})" : "");
            var error = result.Message ?? $"exit code {result.ExitCode}";
            // An uninstaller of the installed version that fails is a failure, but one no automatic retry gets past
            // (PolicyEngine.MarkPreviousUninstallFailed): only the update's own Update tries again.
            await FinishAsync(key, snapshot, x =>
            {
                PolicyEngine.MarkFailed(x, error, doneAt);
                if (result.PreviousUninstallFailed) PolicyEngine.MarkPreviousUninstallFailed(x);
            }, x => InstallHistory.Failed(x, error, doneAt), ct).ConfigureAwait(false);
            RecordEvent(ReportedEventKind.InstallFailed, snapshot.AppId,
                InstallFailedEventText(snapshot.DisplayName, error, took), snapshot.InstalledVersion, snapshot.AvailableVersion);
            if (settings.NotificationsEnabled && Get(key) is { } failed)
            {
                if (await SendNotificationAsync(failed, NotificationKind.Failed, ct).ConfigureAwait(false))
                    await MutateAsync(key, x => x.LastNotifiedUtc = DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            }
        }

        RaiseInstallCompleted(Get(key) ?? snapshot, result.Success);
    }

    /// <summary>
    /// The take-over's word on a running install (<see cref="ProviderOptions.ReinstallOwedChanged"/>, or a tray agent's
    /// <see cref="UserInstallProgressMessage.RemovingInstall"/>): it is about to remove the application, or - with null -
    /// the application is still there. Written before the removal, so a service stopped in the middle installs it again.
    /// </summary>
    private Task RecordReinstallOwedAsync(string key, OwedReinstall? owed, CancellationToken ct) =>
        MutateAsync(key, x =>
        {
            if (x.State != UpdateState.Installing && x.InterruptedAtUtc is null) return;
            if (owed is null) x.ReinstallOwed = null;
            else OwedReinstalls.Mark(x, owed, DateTimeOffset.UtcNow);
        }, ct);

    /// <summary>
    /// Asks the tray agent of every signed-in user to register <paramref name="family"/> for its user
    /// (<see cref="RegisterPackageMessage"/>), after the take-over provisioned that MSIX package for all users as LocalSystem:
    /// Windows registers a provisioned package for existing users only at their next sign-in. Only the family this take-over
    /// just provisioned; a user without a running tray agent gets it at the next sign-in anyway. Best effort, logged.
    /// </summary>
    private async Task RequestPackageRegistrationAsync(PendingUpdate u, string family, string? version, CancellationToken ct)
    {
        if (!AppxPackageProbe.IsValidPackageFamilyName(family))
        {
            _logger.LogWarning("{App}: not asking the tray agents to register '{Family}': not a valid package family name", u.DisplayName, family);
            return;
        }
        var trays = _pipe.Clients.Where(c => c.IsTray).ToList();
        if (trays.Count == 0)
        {
            _logger.LogInformation("{App}: the MSIX package {Family} was provisioned for all users; no tray agent is connected, so users get it at their next sign-in", u.DisplayName, family);
            return;
        }
        foreach (var client in trays)
        {
            var sent = await _pipe.SendAsync(client, new RegisterPackageMessage { PackageFamilyName = family, AppId = u.AppId, DisplayName = u.DisplayName, Version = version }, ct).ConfigureAwait(false);
            if (sent) _logger.LogInformation("{App}: asked {Client} to register the provisioned MSIX package {Family} {Version} for its user", u.DisplayName, client, family, version ?? string.Empty);
            else _logger.LogWarning("{App}: could not ask {Client} to register the MSIX package {Family}; its user gets it at the next sign-in", u.DisplayName, client, family);
        }
    }

    /// <summary>
    /// The check at the install turn, before anything is waited for, closed or started: whether the exe installer winget
    /// would run for a winget update carries the installed version instead of the one the package claims
    /// (<see cref="WingetProvider.CheckInstallerVersionAsync"/>). When it does, the update is held
    /// (<see cref="PolicyEngine.MarkMislabeled"/>) - not a failure: no history entry, cloud event or toast, the reason is
    /// the update's LastError for the tray and the device report - and true is returned. Anything the check cannot tell
    /// lets the install go ahead as before.
    /// </summary>
    private async Task<bool> HoldMislabeledPackageAsync(PendingUpdate u, AppPolicy policy, AgentSettings settings, CancellationToken ct)
    {
        // Nothing is installed that the package could turn out to reinstall: any version is better than none.
        if (u.Source != UpdateSource.Winget || u.WingetUncorrelated || u.ReinstallOwed is not null) return false;
        // An id kept by a state file from before reported ids were checked: nothing is looked up with it.
        if (WingetProvider.SplitIds(u.WingetId).Any(id => !string.IsNullOrWhiteSpace(id) && WingetIdentity.KeepReported(id, policy.WingetId) is null)) return false;
        InstallerVersionCheck? check;
        try
        {
            var options = ProviderOptions.From(settings);
            var provider = new WingetProvider(_loggerFactory.CreateLogger<WingetProvider>(), options) { WingetPathOverride = options.WingetPath };
            check = await provider.CheckInstallerVersionAsync(policy, u, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{App}: the check of winget's installer failed; installing as usual", u.DisplayName);
            return false;
        }
        if (check is not { Mislabeled: true }) return false;

        var message = $"winget's package '{check.WingetId}' {u.AvailableVersion} installs {check.InstallerVersion} ({check.InstallerFileName}), the version already installed; " +
                      "nothing was installed. The package is mislabeled upstream (winget-pkgs) and is checked again at the next attempt.";
        _logger.LogWarning("{App}: {Message} Next automatic attempt in about {Hours} h (not counted as a failure).", u.DisplayName, message,
            (int)PolicyEngine.MislabeledRetryDelay.TotalHours);
        var at = DateTimeOffset.UtcNow;
        // The package that was looked at is that of this version; a newer one that came in meanwhile is not held for it.
        await MutateAsync(u.PendingKey(), x => { if (SameVersion(x.AvailableVersion, u.AvailableVersion)) PolicyEngine.MarkMislabeled(x, check.InstallerVersion, message, at); }, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The wait at the install turn for another installation to release Windows Installer (<see cref="WindowsInstallerWait"/>):
    /// the turn is kept, the tray's card says "Waiting for another installation to finish"
    /// (<see cref="PendingUpdate.WaitingForInstallerSinceUtc"/>), and the log says who holds Windows Installer. No
    /// "Installing" toast and no install clock: the install has not started. When Windows Installer is still busy after
    /// <see cref="WindowsInstallerWait.MaxWait"/> the turn is handed on and the update is put back for a later attempt
    /// (<see cref="PolicyEngine.MarkInstallerBusy"/>) - not a failure, and the user's deferrals are untouched. Only when that
    /// has been going on for a day is it one (<see cref="PolicyEngine.HoldsForInstaller"/>).
    /// </summary>
    private async Task<WindowsInstallerWaitResult> WaitForWindowsInstallerAsync(PendingUpdate u, CancellationToken ct)
    {
        var key = u.PendingKey();
        var wait = await WindowsInstallerWait.WaitUntilFreeAsync(WindowsInstallerBusy, async () =>
        {
            _logger.LogInformation("{App}: another installation is using Windows Installer; waiting up to {Max} min for it to finish before installing",
                u.DisplayName, (int)WindowsInstallerWait.MaxWait.TotalMinutes);
            LogWindowsInstallerHolders(u.DisplayName, ct);
            await MutateAsync(key, x => x.WaitingForInstallerSinceUtc = DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        }, ct, delay: WindowsInstallerDelay).ConfigureAwait(false);
        if (!wait.WasBusy) return wait;

        if (wait.Free)
        {
            _logger.LogInformation("{App}: Windows Installer is free again after {Duration}; installing", u.DisplayName, InstallHistory.FormatDuration(wait.Waited));
            await MutateAsync(key, x => x.WaitingForInstallerSinceUtc = null, ct).ConfigureAwait(false);
            return wait;
        }

        var holders = LogWindowsInstallerHolders(u.DisplayName, ct);
        var at = DateTimeOffset.UtcNow;
        if (Get(key) is { } latest && !PolicyEngine.HoldsForInstaller(latest, at))
        {
            await FailAtTurnAsync(latest, LongBusyMessage(latest, at, holders), ct).ConfigureAwait(false);
            return wait;
        }
        _logger.LogWarning("{App}: Windows Installer is still busy after {Duration}; handing the install turn on and trying again in about {Retry} min (not counted as a failure)",
            u.DisplayName, InstallHistory.FormatDuration(wait.Waited), (int)PolicyEngine.InstallerBusyRetryDelay.TotalMinutes);
        await MutateAsync(key, x => PolicyEngine.MarkInstallerBusy(x, at), ct).ConfigureAwait(false);
        return wait;
    }

    /// <summary>The failure message for an update that <see cref="PolicyEngine.HoldsForInstaller"/> no longer holds; the attempt that just ended counts too.</summary>
    private static string LongBusyMessage(PendingUpdate u, DateTimeOffset at, IReadOnlyList<WindowsInstallerProcess> holders) =>
        WindowsInstallerActivity.DescribeLongBusy(u.DisplayName, at - (u.InstallerBusySinceUtc ?? at), u.InstallerBusyRefusals + 1, holders);

    /// <summary>
    /// Logs the msiexec.exe processes other than the Windows Installer service (<c>msiexec.exe /V</c>) with pid, session,
    /// command line and parent: one of them holds Windows Installer. When there is none, the installing process calls
    /// Windows Installer itself (Windows Update, the Intune agent, a setup.exe). Best effort: a WMI failure is a debug line.
    /// Returns what it found.
    /// </summary>
    private IReadOnlyList<WindowsInstallerProcess> LogWindowsInstallerHolders(string displayName, CancellationToken ct)
    {
        try
        {
            var installers = WindowsInstallerActivity.FindInstallers(ct);
            if (installers.Count == 0)
                _logger.LogInformation("{App}: no msiexec.exe besides the Windows Installer service is running; the installing process uses Windows Installer directly", displayName);
            foreach (var p in installers)
                _logger.LogInformation("{App}: Windows Installer is in use by {Installer}", displayName, p.Describe());
            return installers;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{App}: could not list the msiexec.exe processes", displayName);
            return [];
        }
    }

    // =====================================================================================================================
    // Downloading the installer ahead of the close prompt
    // =====================================================================================================================

    /// <summary>The updates whose installer is being downloaded ahead right now (they hold the install turn).</summary>
    private readonly ConcurrentDictionary<string, byte> _prefetching = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A download a tray agent was asked for (<see cref="RunUserPrefetchMessage"/>): its acknowledgement, then its result.</summary>
    private sealed class UserPrefetchWait(string connectionId, string key)
    {
        public string ConnectionId { get; } = connectionId;
        public string Key { get; } = key;
        public TaskCompletionSource<bool> Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<InstallerPrefetchResult?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Downloads asked of tray agents, by the request's message id.</summary>
    private readonly ConcurrentDictionary<string, UserPrefetchWait> _pendingUserPrefetches = new();

    /// <summary>Tray connections that did not acknowledge a download request (an agent older than this service): they are asked first, as before.</summary>
    private readonly ConcurrentDictionary<string, byte> _prefetchUnsupported = new();

    /// <summary>How long the service waits for a tray agent to acknowledge a download request before it asks the user first instead.</summary>
    private static readonly TimeSpan UserPrefetchAckTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The update carries a usable installer downloaded ahead (<see cref="PolicyEngine.HasUsablePrefetch"/>), and the file is still there.</summary>
    private static bool PrefetchReady(PendingUpdate u, DateTimeOffset now) =>
        PolicyEngine.HasUsablePrefetch(u, now) && File.Exists(u.PrefetchedInstallerPath);

    /// <summary>
    /// Whether the installer of <paramref name="u"/> can be downloaded ahead now: by the service itself for a machine-wide
    /// update, by the user's tray agent for a per-user one - when one is connected that has not shown it ignores the request.
    /// </summary>
    private bool CanPrefetchFor(PendingUpdate u) =>
        u.Context == InstallContext.System
        || (ClientFor(u.UserSid) is { } client && !_prefetchUnsupported.ContainsKey(client.ConnectionId));

    /// <summary>An installer downloaded ahead that a tracked update points at, with whose winget folder it lies in.</summary>
    private readonly record struct PrefetchedInstaller(string Key, string Path, InstallContext Context, string? UserSid);

    /// <summary>The installers downloaded ahead that the tracked updates point at.</summary>
    private List<PrefetchedInstaller> PrefetchedInstallers() =>
        _state.Updates.Values.Where(u => !string.IsNullOrWhiteSpace(u.PrefetchedInstallerPath))
            .Select(u => new PrefetchedInstaller(u.Key, u.PrefetchedInstallerPath!, u.Context, u.UserSid)).ToList();

    /// <summary>
    /// Gets rid of an installer downloaded ahead that is no longer wanted, and says what happened for the log. SYSTEM's own
    /// (a machine-wide update's) the service deletes itself, and only in SYSTEM's winget temp folders. A per-user one lies in
    /// the user's profile, where the service - LocalSystem - never deletes anything a user could have pointed elsewhere: the
    /// user's tray agent is asked to (<see cref="DiscardUserPrefetchMessage"/>), and deletes only under its own winget folder.
    /// </summary>
    private string DiscardPrefetchedInstaller(string key, InstallContext context, string? userSid, string path)
    {
        if (context == InstallContext.System)
        {
            if (!WingetPrefetch.IsOwnInstallerPath(path, InstallProgressTracker.DefaultWingetTempRoots())) return "left alone (not in SYSTEM's winget folder):";
            return WingetPrefetch.DeleteInstaller(path) ? "deleted" : "already gone:";
        }
        if (!File.Exists(path)) return "already gone:";
        if (ClientFor(userSid) is not { } client) return "left in the user's winget folder (no tray agent connected):";
        _ = _pipe.SendAsync(client, new DiscardUserPrefetchMessage { UpdateKey = key, Path = path });
        return "asked the user's tray agent to delete";
    }

    /// <summary>
    /// Gets rid of the installers downloaded ahead that a change to the tracked updates left without use
    /// (<see cref="PolicyEngine.StalePrefetches"/>: the update is gone, installed, superseded by a newer version, or the
    /// download grew too old; see <see cref="DiscardPrefetchedInstaller"/>) and forgets them on the update. Called under the
    /// policy lock; the caller saves.
    /// </summary>
    private void DeleteStalePrefetches(IReadOnlyList<PrefetchedInstaller> before, DateTimeOffset now)
    {
        if (before.Count == 0) return;
        var stale = PolicyEngine.StalePrefetches(before.Select(p => (p.Key, p.Path)), _state.Updates, now);
        foreach (var (key, path) in stale)
        {
            var owner = before.First(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase) && string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase));
            var action = DiscardPrefetchedInstaller(key, owner.Context, owner.UserSid, path);
            if (_state.Updates.TryGetValue(key, out var u) && string.Equals(u.PrefetchedInstallerPath, path, StringComparison.OrdinalIgnoreCase))
                PolicyEngine.ClearPrefetch(u);
            _logger.LogInformation("{Key}: the installer downloaded ahead is no longer needed (installed, superseded by a newer version, dropped, or too old); {Action} {Path}",
                key, action, path);
        }
    }

    /// <summary>
    /// After an install attempt: the installer downloaded ahead is forgotten. When it is still there under the agent's name,
    /// winget did not take it - its upgrade selected another installer (one of the installed copy's type) or another version -
    /// and downloaded for itself; it is discarded (<see cref="DiscardPrefetchedInstaller"/>). Gone means winget found it,
    /// renamed it and (after a successful install) removed it. An attempt refused before it could install (Windows Installer
    /// busy, the network gone) keeps it for the next one.
    /// </summary>
    private async Task ReleasePrefetchAfterInstallAsync(string key, InstallResult result, CancellationToken ct)
    {
        if (Get(key) is not { PrefetchedInstallerPath: { } path } u) return;
        var stillThere = File.Exists(path);
        if (!result.Success && (result.InstallerBusy || result.NetworkUnavailable) && stillThere)
        {
            _logger.LogDebug("{App}: keeping the installer downloaded ahead for the next attempt: {Path}", u.DisplayName, path);
            return;
        }
        if (stillThere)
            _logger.LogInformation("{App}: winget did not use the installer downloaded ahead: it selected another installer or version and downloaded for itself; {Action} {Path}",
                u.DisplayName, DiscardPrefetchedInstaller(key, u.Context, u.UserSid, path), path);
        else
            _logger.LogInformation("{App}: winget used the installer downloaded ahead (it is no longer at {Path})", u.DisplayName, path);
        await MutateAsync(key, PolicyEngine.ClearPrefetch, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads the installer of <paramref name="u"/> ahead of its close prompt, at its install turn: by the service itself
    /// (<see cref="WingetProvider.PrefetchInstallerAsync"/> as SYSTEM) for a machine-wide update, by the user's tray agent for
    /// a per-user one. The card says "Downloading … you'll be asked to close it when it's ready"
    /// (<see cref="PendingUpdate.PrefetchingSinceUtc"/>), with the download's progress. Nothing is closed and nothing is
    /// installed here, and a failed download never prompts or closes anything by itself: the network gone is a network hold
    /// (<see cref="PolicyEngine.MarkNetworkUnavailable"/>; false is returned and the turn ends); winget's own failure (or an
    /// installer winget does not download first, MSIX) is remembered for the version (<see cref="PolicyEngine.MarkPrefetchSkipped"/>);
    /// a tray agent that could not be reached is not. Either way the turn goes on as before: it asks, and winget downloads
    /// after the close. True when the turn goes on.
    /// </summary>
    private async Task<bool> PrefetchAtTurnAsync(PendingUpdate u, AppPolicy policy, AgentSettings settings, IReadOnlyList<BlockingProcessInfo> running, CancellationToken ct)
    {
        var key = u.PendingKey();
        var version = u.AvailableVersion;
        var stale = u.PrefetchedInstallerPath;
        _logger.LogInformation("{App}: {Processes} running; downloading the {Version} installer first ({Context}), the user is asked to close it once it is on disk",
            u.DisplayName, BlockingProcessInfo.Describe(running), version, u.Context == InstallContext.User ? $"in the session of {u.UserSid}" : "as SYSTEM");
        // A download of this update that is gone or no longer usable (another version, too old) is not kept next to the new one.
        if (stale is not null)
            _logger.LogInformation("{App}: the earlier installer downloaded ahead is not usable any more; {Action} {Path}", u.DisplayName,
                DiscardPrefetchedInstaller(key, u.Context, u.UserSid, stale), stale);

        _prefetching[key] = 0;
        _progress.Begin(key);
        var sw = Stopwatch.StartNew();
        InstallerPrefetchResult result;
        var transport = false;
        var finished = false;
        try
        {
            await MutateAsync(key, x => { PolicyEngine.ClearPrefetch(x); x.PrefetchingSinceUtc = DateTimeOffset.UtcNow; }, ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, settings.InstallTimeoutMinutes) + 5));
            try
            {
                if (u.Context == InstallContext.System)
                {
                    // SYSTEM's winget downloads the way WingetDownloader says (a no-op once applied), as it will at the install.
                    if (_wingetDownloader is not null)
                        await _wingetDownloader.EnsureAppliedAsync(settings, ct).ConfigureAwait(false);
                    var options = ProviderOptions.From(settings);
                    var provider = new WingetProvider(_loggerFactory.CreateLogger<WingetProvider>(), options) { WingetPathOverride = options.WingetPath };
                    using var tracker = CreateProgressTracker(key, u, options);
                    var progress = new LineProgress(line => { _logger.LogDebug("[{App}] {Line}", u.DisplayName, line); tracker.Report(line); });
                    result = await provider.PrefetchInstallerAsync(policy, u, ExecutionContextInfo.System, progress, timeout.Token).ConfigureAwait(false);
                }
                else
                {
                    (result, transport) = await RequestUserPrefetchAsync(u, settings, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                result = InstallerPrefetchResult.Fail($"The download took longer than {Math.Max(1, settings.InstallTimeoutMinutes) + 5} minutes.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "{App}: downloading the installer ahead failed", u.DisplayName);
                result = InstallerPrefetchResult.Fail(ex.Message);
            }
            finished = true;
        }
        finally
        {
            _prefetching.TryRemove(key, out _);
            _progress.End(key);
            // Stopped midway (the service stops, the agent replaces itself): the card must not keep saying "Downloading".
            if (!finished)
            {
                try { await MutateAsync(key, x => x.PrefetchingSinceUtc = null, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogDebug(ex, "{App}: could not clear the download state", u.DisplayName); }
            }
        }

        var at = DateTimeOffset.UtcNow;
        var latest = Get(key);
        if (result.Success && result.FilePath is { } path)
        {
            // A scan may have brought a newer version meanwhile: this download is of no use for it.
            if (latest is null || !string.Equals(latest.AvailableVersion, version, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("{App}: the {Version} installer was downloaded, but the update {Now} meanwhile; {Action} {Path}", u.DisplayName, version,
                    latest is null ? "was dropped" : $"offers {latest.AvailableVersion}", DiscardPrefetchedInstaller(key, u.Context, u.UserSid, path), path);
                if (latest is not null) await MutateAsync(key, x => x.PrefetchingSinceUtc = null, ct).ConfigureAwait(false);
                return latest is not null;
            }
            _logger.LogInformation("{App}: the {Version} installer is on disk after {Duration} ({Type}, {Size}): {Path}; asking for the application to be closed now",
                u.DisplayName, version, InstallHistory.FormatDuration(sw.Elapsed), result.InstallerType ?? "type unknown",
                result.Bytes is { } b ? InstallProgressFeed.FormatBytes(b) : "size unknown", path);
            await MutateAsync(key, x => PolicyEngine.MarkPrefetched(x, version!, path, at), ct).ConfigureAwait(false);
            return true;
        }

        if (result.NetworkUnavailable && latest is not null && PolicyEngine.HoldsForNetwork(latest, at))
        {
            // As for an install the network refused: nothing about the update, not a failure; asked again in NetworkRetryDelay.
            var reason = result.Message ?? "The network was unavailable, so the installer could not be downloaded.";
            _logger.LogWarning("{App}: the installer could not be downloaded ahead of the close prompt after {Duration}; nothing was closed, trying again in about {Retry} min (not counted as a failure): {Message}",
                u.DisplayName, InstallHistory.FormatDuration(sw.Elapsed), (int)PolicyEngine.NetworkRetryDelay.TotalMinutes, reason);
            await MutateAsync(key, x => { x.PrefetchingSinceUtc = null; PolicyEngine.MarkNetworkUnavailable(x, reason, at); }, ct).ConfigureAwait(false);
            return false;
        }

        if (transport)
        {
            // The tray agent could not be asked (gone, or too old to answer): nothing about the package, so not remembered.
            _logger.LogInformation("{App}: the installer could not be downloaded ahead in the user's session ({Reason}); asking for the application to be closed first, winget downloads after that",
                u.DisplayName, result.Message);
            if (latest is not null) await MutateAsync(key, x => x.PrefetchingSinceUtc = null, ct).ConfigureAwait(false);
            return latest is not null;
        }
        if (result.NotApplicable)
            _logger.LogInformation("{App}: the installer is not downloaded ahead ({Reason}); asking for the application to be closed first, winget downloads after that",
                u.DisplayName, result.Message);
        else
            _logger.LogWarning("{App}: downloading the installer ahead failed after {Duration} ({Reason}); asking for the application to be closed first, as before - winget downloads after that. Not tried ahead again for {Version}",
                u.DisplayName, InstallHistory.FormatDuration(sw.Elapsed), result.Message, version);
        if (latest is not null) await MutateAsync(key, x => PolicyEngine.MarkPrefetchSkipped(x, version), ct).ConfigureAwait(false);
        return latest is not null;
    }

    /// <summary>
    /// Asks the tray agent of the update's user to download the installer ahead in its session (<see cref="RunUserPrefetchMessage"/>):
    /// first its acknowledgement (at most <see cref="UserPrefetchAckTimeout"/>; an older agent never gives one, and is then not
    /// asked again on that connection), then its result. <c>Transport</c> is true when the agent could not be asked or did not
    /// answer (none connected, no acknowledgement, disconnected): that says nothing about the package. Never throws for a
    /// missing or vanished agent.
    /// </summary>
    private async Task<(InstallerPrefetchResult Result, bool Transport)> RequestUserPrefetchAsync(PendingUpdate u, AgentSettings settings, CancellationToken ct)
    {
        var client = ClientFor(u.UserSid);
        if (client is null) return (InstallerPrefetchResult.Skip("no tray agent is connected for the user"), true);
        var message = new RunUserPrefetchMessage
        {
            Update = u.Clone(),
            TimeoutMinutes = settings.InstallTimeoutMinutes,
            ProxyUrl = string.IsNullOrWhiteSpace(settings.ProxyUrl) ? null : settings.ProxyUrl,
            WingetGlobalArgs = string.IsNullOrWhiteSpace(settings.WingetGlobalArgs) ? null : settings.WingetGlobalArgs,
        };
        var wait = new UserPrefetchWait(client.ConnectionId, u.PendingKey());
        _pendingUserPrefetches[message.MessageId] = wait;
        try
        {
            if (!await _pipe.SendAsync(client, message, ct).ConfigureAwait(false))
                return (InstallerPrefetchResult.Fail("Could not reach the tray agent"), true);
            await Task.WhenAny(wait.Acknowledged.Task, wait.Result.Task, Task.Delay(UserPrefetchAckTimeout, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!wait.Acknowledged.Task.IsCompleted && !wait.Result.Task.IsCompleted)
            {
                _prefetchUnsupported[client.ConnectionId] = 0;
                _logger.LogInformation("{Client} did not acknowledge the download of {App}'s installer within {Seconds:F0} s (an agent older than the service?); its users are asked first, as before",
                    client, u.DisplayName, UserPrefetchAckTimeout.TotalSeconds);
                return (InstallerPrefetchResult.Skip("the tray agent does not download installers ahead"), true);
            }
            var answer = await wait.Result.Task.WaitAsync(ct).ConfigureAwait(false);
            return answer is null
                ? (InstallerPrefetchResult.Fail("The tray agent disconnected during the download"), true)
                : (answer, false);
        }
        finally { _pendingUserPrefetches.TryRemove(message.MessageId, out _); }
    }

    // =====================================================================================================================
    // Install progress
    // =====================================================================================================================

    /// <summary>
    /// A tracker for an install the service runs itself: winget's lines and its download folder become phase and byte
    /// counts for <paramref name="key"/>, sized through the configured proxy. When SYSTEM's winget downloads with WinINet
    /// (WingetDownloader) Delivery Optimization is not asked: the download folder is the source.
    /// </summary>
    private InstallProgressTracker CreateProgressTracker(string key, PendingUpdate u, ProviderOptions options) =>
        new(p => PublishProgress(key, u.DisplayName, p),
            _loggerFactory.CreateLogger<InstallProgressTracker>(),
            InstallProgressTracker.CreateContentLengthResolver(options.ProxyUrl),
            wingetId: u.Source == UpdateSource.Winget ? WingetProvider.SplitIds(u.WingetId).FirstOrDefault() : null,
            version: u.Source == UpdateSource.Winget ? u.AvailableVersion : null,
            deliveryOptimization: _wingetDownloader?.WinInetInEffect != true);

    /// <summary>
    /// A new progress snapshot of a running install (from the service's own tracker or from the tray): logged when the
    /// phase changes and broadcast at the feed's pace (<see cref="InstallProgressFeed"/>). Never saved, never throws.
    /// </summary>
    private void PublishProgress(string key, string displayName, InstallProgress progress)
    {
        try
        {
            // An install, or the download of its installer ahead of the close prompt.
            if (Get(key) is not { } tracked || (tracked.State != UpdateState.Installing && tracked.PrefetchingSinceUtc is null)) return;
            var (broadcast, step) = _progress.Offer(key, progress, DateTimeOffset.UtcNow);
            if (step is not null) _logger.LogInformation("{App}: {Step}", displayName, step);
            if (broadcast) _ = BroadcastProgressAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Publishing the install progress of {Key} failed", key);
        }
    }

    private async Task BroadcastProgressAsync()
    {
        try { await BroadcastStateAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Broadcasting install progress failed"); }
    }

    /// <summary>
    /// Passes every line straight on, on the reporting thread. <see cref="Progress{T}"/> posts each line to the thread
    /// pool when there is no synchronization context (the service has none), so two lines could arrive out of order and
    /// the phase step back.
    /// </summary>
    private sealed class LineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    /// <summary>
    /// The cloud event text of a failed install: "{App}: {message}", or with a timed install
    /// "{App} failed after 3 min 27 s: {message}". Pure, so the format is testable.
    /// </summary>
    public static string InstallFailedEventText(string displayName, string message, TimeSpan? duration = null) =>
        duration is { } d ? $"{displayName} failed after {InstallHistory.FormatDuration(d)}: {message}" : $"{displayName}: {message}";

    // =====================================================================================================================
    // Notifications / prompts
    // =====================================================================================================================

    private IEnumerable<PipeClientConnection> TargetsFor(PendingUpdate u) =>
        u.Context == InstallContext.System
            ? _pipe.Clients.Where(c => c.IsTray)
            : _pipe.Clients.Where(c => c.IsTray && string.Equals(c.UserSid, u.UserSid, StringComparison.OrdinalIgnoreCase));

    private async Task<bool> SendNotificationAsync(PendingUpdate u, NotificationKind kind, CancellationToken ct, string? extra = null)
    {
        var (title, body) = ComposeNotification(u, kind);
        if (extra is not null) body = body + " " + extra;
        var sent = false;
        foreach (var c in TargetsFor(u).ToList())
        {
            if (await _pipe.SendAsync(c, new NotifyMessage { Kind = kind, Title = title, Body = body, Update = u.Clone() }, ct).ConfigureAwait(false)) sent = true;
        }
        if (sent) _logger.LogInformation("Notified {Kind} for {App}: {Body}", kind, u.DisplayName, body);
        else _logger.LogDebug("No tray agent to notify for {App} ({Kind})", u.DisplayName, kind);
        return sent;
    }

    private async Task<bool> SendPromptCloseAsync(PendingUpdate u, CancellationToken ct)
    {
        var sent = false;
        foreach (var c in TargetsFor(u).ToList())
        {
            if (await _pipe.SendAsync(c, new PromptCloseMessage { Update = u.Clone() }, ct).ConfigureAwait(false)) sent = true;
        }
        if (sent) _logger.LogInformation("Prompted to close {Processes} for {App}{Force}", string.Join(", ", u.BlockingProcesses), u.DisplayName,
            u.ForceCloseAtUtc is { } f ? $" (forced close at {f.ToLocalTime():t})" : "");
        return sent;
    }

    public static (string Title, string Body) ComposeNotification(PendingUpdate u, NotificationKind kind)
    {
        var version = string.IsNullOrEmpty(u.AvailableVersion) ? "" : $" {u.AvailableVersion}";
        return kind switch
        {
            NotificationKind.UpdateAvailable => ($"Update available: {u.DisplayName}",
                $"{u.DisplayName}{version} is ready to install." + (u.Mandatory && u.DeadlineUtc is { } d ? $" Required by {d.ToLocalTime():f}." : "")),
            NotificationKind.DeadlineApproaching => ($"Update required soon: {u.DisplayName}",
                $"{u.DisplayName}{version} must be installed by {u.DeadlineUtc?.ToLocalTime():f}. Install now to avoid interruption."),
            NotificationKind.CloseApplications => ($"Close {u.DisplayName} to update",
                $"Please close {string.Join(", ", u.BlockingProcesses)} so {u.DisplayName}{version} can be installed." +
                (u.ForceCloseAtUtc is { } f ? $" It will be closed automatically at {f.ToLocalTime():t}." : "")),
            NotificationKind.Installing => ($"Installing {u.DisplayName}", $"{u.DisplayName}{version} is being installed."),
            NotificationKind.Installed => ($"{u.DisplayName} updated", $"{u.DisplayName} {(u.RebootPending || u.AppRestartPending ? u.AvailableVersion : u.InstalledVersion ?? u.AvailableVersion)} was installed successfully."),
            NotificationKind.Failed when u.ReinstallOwed is not null => OwedReinstalls.FailedNotification(u),
            NotificationKind.Failed => ($"Update failed: {u.DisplayName}", $"{u.DisplayName}{version} could not be installed. {u.LastError}".Trim()),
            _ => (AgentSettings.ProductName, u.DisplayName),
        };
    }

    // =====================================================================================================================
    // IPC
    // =====================================================================================================================

    private static readonly TimeSpan ScanOnConnectThreshold = TimeSpan.FromMinutes(10);

    private async Task OnClientConnectedAsync(PipeClientConnection conn)
    {
        // A tray agent for a user who was not present at the last scan: their per-user applications have not been
        // checked yet, so run a scan soon instead of waiting for the next scheduled one.
        if (conn.IsTray && !_scanInProgress && (_state.LastScanUtc is null || DateTimeOffset.UtcNow - _state.LastScanUtc.Value > ScanOnConnectThreshold))
        {
            _logger.LogInformation("Tray agent {Client} connected and the last scan is {Age}; scheduling a scan", conn,
                _state.LastScanUtc is null ? "unknown" : $"{(DateTimeOffset.UtcNow - _state.LastScanUtc.Value).TotalMinutes:F0} min old");
            RequestScan();
        }
        // The user whose install was cut off is back: whether it finished is the first thing to find out. A scan that is
        // running began too early to tell, so this one follows it.
        if (conn.IsTray && _state.Updates.Values.Where(u => u.InterruptedAtUtc is not null && string.Equals(u.UserSid, conn.UserSid, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } interrupted)
        {
            _logger.LogInformation("Tray agent {Client} is back after an interrupted install of {Apps}; scheduling a scan", conn, string.Join(", ", interrupted.Select(u => u.DisplayName)));
            RequestScan();
        }
        await _pipe.SendAsync(conn, BuildState(conn)).ConfigureAwait(false);
        // Re-issue outstanding close prompts so a freshly started agent shows the dialog again.
        foreach (var u in _state.Updates.Values.Where(u => u.State == UpdateState.WaitingForClose && IsVisibleTo(u, conn)).ToList())
            await _pipe.SendAsync(conn, new PromptCloseMessage { Update = u.Clone() }).ConfigureAwait(false);
    }

    /// <summary>A tray agent went away: end every wait that depended on it instead of running into the long timeouts.</summary>
    private async Task OnClientDisconnectedAsync(PipeClientConnection conn)
    {
        foreach (var kv in _pendingUserScans.Where(kv => kv.Value.ConnectionId == conn.ConnectionId))
            kv.Value.Tcs.TrySetResult(null);
        foreach (var kv in _pendingUserPackageLists.Where(kv => kv.Value.ConnectionId == conn.ConnectionId))
            kv.Value.Tcs.TrySetResult(new UserPackageListResultMessage { ListId = kv.Key, Error = "The tray agent disconnected" });
        foreach (var kv in _pendingUserInstalls.Where(kv => kv.Value.ConnectionId == conn.ConnectionId))
            kv.Value.Tcs.TrySetResult(null); // interrupted, see HoldInterruptedInstallAsync
        foreach (var kv in _pendingCloses.Where(kv => kv.Value.ConnectionId == conn.ConnectionId))
            kv.Value.Tcs.TrySetResult(new ProcessesClosedMessage { UpdateKey = string.Empty });
        foreach (var kv in _pendingUserPrefetches.Where(kv => kv.Value.ConnectionId == conn.ConnectionId))
        {
            kv.Value.Acknowledged.TrySetResult(false);
            kv.Value.Result.TrySetResult(null);
        }
        _prefetchUnsupported.TryRemove(conn.ConnectionId, out _);
        // Gone again, in the middle of an install it had come back with: only a check from now on can tell.
        foreach (var underway in _userInstallsUnderway.Where(kv => kv.Value.ConnectionId == conn.ConnectionId).ToList())
        {
            _systemHandOvers.TryRemove(underway.Key, out _);
            // This very entry: the agent may be back already, and have said the same on its new connection.
            await RestartInterruptionAsync(underway.Key, () => _userInstallsUnderway.TryRemove(underway)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// An interrupted install turned out to have gone on until now: the check that settles it has to begin after this moment.
    /// Returns whether <paramref name="key"/> is such an update.
    /// </summary>
    /// <param name="release">
    /// Takes the update off the list of those a scan leaves alone. At the same moment as the interruption is dated, under the
    /// lock a scan is merged under: before that an early scan would count, and after it the one that settles it would not.
    /// </param>
    private async Task<bool> RestartInterruptionAsync(string key, Action release)
    {
        var found = false;
        var released = false;
        if (Get(key)?.InterruptedAtUtc is not null) await MutateAsync(key, x =>
        {
            release();
            released = true;
            if (x.InterruptedAtUtc is null) return;
            x.InterruptedAtUtc = Clock();
            OwedReinstalls.RecordFailure(x, InstallResult.Fail("interrupted"), x.InterruptedAtUtc.Value);
            found = true;
        }, CancellationToken.None).ConfigureAwait(false);
        if (!released) release(); // no longer tracked, or no longer interrupted
        return found;
    }

    /// <summary>
    /// A tray agent that is back says it still runs an install the service had given up on. Only for the very request the
    /// update was interrupted with, from the update's own user.
    /// </summary>
    private async Task HandleStillRunningAsync(PipeClientConnection conn, UserInstallProgressMessage m, string requestId, CancellationToken ct)
    {
        if (!IsOwner(conn, m.UpdateKey) || Get(m.UpdateKey) is not { InterruptedAtUtc: not null } u || !string.Equals(u.UserInstallRequestId, requestId, StringComparison.Ordinal))
        {
            _logger.LogDebug("{Client} still runs an install of {Key} the service does not know (any more)", conn, m.UpdateKey);
            return;
        }
        _userInstallsUnderway[m.UpdateKey] = (requestId, conn.ConnectionId);
        _logger.LogInformation("{App}: {Client} still runs the interrupted install; waiting for its result", u.DisplayName, conn);
        if (m.RemovingInstall is { } removing)
            await RecordReinstallOwedAsync(m.UpdateKey, removing ? m.ReinstallOwed ?? new OwedReinstall() : null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The outcome of a user-context install. With a request id it goes to exactly that attempt, be it the one the service is
    /// waiting for or one it had to give up on when the connection was lost; without one (an older agent) only to the install
    /// waiting on this very connection. Anything else settles nothing: it belongs to an attempt that has been replaced or
    /// recorded, and a success among those only makes the service look again.
    /// </summary>
    private async Task HandleUserInstallResultAsync(PipeClientConnection conn, UserInstallResultMessage m, CancellationToken ct)
    {
        var result = m.Result ?? InstallResult.Fail("The tray agent answered without a result");
        var owner = IsOwner(conn, m.UpdateKey);
        if (owner && _pendingUserInstalls.TryGetValue(m.UpdateKey, out var pending)
            && (m.RequestId is null ? pending.ConnectionId == conn.ConnectionId : string.Equals(m.RequestId, pending.RequestId, StringComparison.Ordinal))
            && pending.Tcs.TrySetResult(result)) return;

        if (!owner || m.RequestId is null || await ClaimInterruptedInstallAsync(m.UpdateKey, m.RequestId, ct).ConfigureAwait(false) is not { } snapshot)
        {
            _logger.LogWarning("Ignoring an install result for {Key} from {Client} that no install is waiting for (success={Success})", m.UpdateKey, conn, result.Success);
            if (owner && result.Success) RequestScan();
            return;
        }
        _logger.LogInformation("{App}: {Client} delivers the result of the interrupted install: success={Success}", snapshot.DisplayName, conn, result.Success);
        try { await RecordResultAsync(m.UpdateKey, snapshot, result, null, snapshot.ReinstallOwed is not null, _settings.Current, ct).ConfigureAwait(false); }
        finally
        {
            // Should recording it have thrown: not left as installing. An attempt that has begun since carries a request id.
            if (Get(m.UpdateKey) is { State: UpdateState.Installing, UserInstallRequestId: null })
                await MutateAsync(m.UpdateKey, x => { if (x.UserInstallRequestId is null) PolicyEngine.ReleaseInterrupted(x); }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes the interrupted install <paramref name="requestId"/> of an update for recording its late result: marked as
    /// installing again, so neither a scan nor the policy tick touches it meanwhile. Returns the update as it was, or null
    /// when that request is not (or no longer) an open one.
    /// </summary>
    private async Task<PendingUpdate?> ClaimInterruptedInstallAsync(string key, string requestId, CancellationToken ct)
    {
        await _policyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Get(key) is not { State: not (UpdateState.Installing or UpdateState.Installed) } u || !string.Equals(u.UserInstallRequestId, requestId, StringComparison.Ordinal)) return null;
            var before = u.Clone();
            PolicyEngine.MarkInstalling(u);
            _userInstallsUnderway.TryRemove(key, out _);
            _systemHandOvers.TryRemove(key, out _);
            return before;
        }
        finally { _policyLock.Release(); }
    }

    private async Task OnMessageAsync(PipeClientConnection conn, IpcMessage message)
    {
        var ct = CancellationToken.None;
        switch (message)
        {
            case HelloMessage hello:
                _logger.LogInformation("Hello from {Client}: agent {Version}, session {Session} (pipe says {PipeSession})", conn, hello.AgentVersion, hello.SessionId, conn.SessionId);
                await _pipe.SendAsync(conn, BuildState(conn), ct).ConfigureAwait(false);
                break;

            case GetStateMessage:
                await _pipe.SendAsync(conn, BuildState(conn), ct).ConfigureAwait(false);
                break;

            case RepairPrerequisitesMessage:
                if (conn.Kind != IpcClientKind.Admin)
                {
                    _logger.LogWarning("{Client} requested a prerequisite repair but is not an admin client; ignored", conn);
                    await _pipe.SendAsync(conn, new AckMessage { InReplyTo = message.MessageId, Ok = false, Message = "Only the admin console may repair prerequisites" }, ct).ConfigureAwait(false);
                    break;
                }
                if (_prerequisiteRepairRunning == 1)
                {
                    await _pipe.SendAsync(conn, new AckMessage { InReplyTo = message.MessageId, Ok = true, Message = "Repair already in progress" }, ct).ConfigureAwait(false);
                    break;
                }
                _logger.LogInformation("{Client} requested a prerequisite repair", conn);
                _ = Task.Run(() => EnsurePrerequisitesAsync($"requested by {conn}", force: true, CancellationToken.None));
                await _pipe.SendAsync(conn, new AckMessage { InReplyTo = message.MessageId, Ok = true, Message = "Repair started" }, ct).ConfigureAwait(false);
                break;

            case UpdateAgentMessage m:
                await HandleAgentUpdateRequestAsync(conn, m, ct).ConfigureAwait(false);
                break;

            case RequestScanMessage:
                _logger.LogInformation("{Client} requested a scan", conn);
                RequestScan();
                await _pipe.SendAsync(conn, new AckMessage { InReplyTo = message.MessageId, Message = "Scan queued" }, ct).ConfigureAwait(false);
                break;

            case InstallNowMessage m:
                // CloseBlockingProcesses means the user pressed "Close apps and update": the tray has already closed
                // and killed everything in its own session, so what is left needs SYSTEM rights and is ours to end.
                // A pick of this one update (its card's Update button, a toast, Close apps and update) goes before the
                // other queued installs at the next turn; the install that is running is never interrupted.
                var picked = m.Prioritize || m.CloseBlockingProcesses;
                await HandleUserActionAsync(conn, m.CloseBlockingProcesses ? "close apps and update" : picked ? "update this one first" : "install now", m.UpdateKey, m.MessageId, u =>
                {
                    // "Update all" (a request that does not pick this one) leaves out an update whose installed version's
                    // uninstaller fails: it would only fail again. Its own Update button still tries.
                    if (!picked && u.NeedsManualUninstall())
                        return $"{u.DisplayName} is not part of \"Update all\": the uninstaller of the installed {u.InstalledVersion} fails. Use its own Update button after repairing or uninstalling it.";
                    PolicyEngine.RequestInstall(u, picked ? DateTimeOffset.UtcNow : null);
                    if (m.CloseBlockingProcesses) PolicyEngine.RequestForcedClose(u, DateTimeOffset.UtcNow, m.CloseRequestedUtc);
                    return null;
                }, ct).ConfigureAwait(false);
                await EvaluatePoliciesAsync(ct).ConfigureAwait(false);
                break;

            case DeferMessage m:
                await HandleUserActionAsync(conn, $"defer {m.Minutes} min", m.UpdateKey, m.MessageId, u =>
                {
                    if (!PolicyEngine.TryDefer(u, m.Minutes, DateTimeOffset.UtcNow, out var reason)) return reason ?? "Deferral not allowed";
                    RecordEvent(ReportedEventKind.Deferred, u.AppId,
                        $"{u.DisplayName} deferred {m.Minutes} min by {conn} (deferral {u.DeferralCount}/{(u.MaxDeferrals == 0 ? "unlimited" : u.MaxDeferrals.ToString())})");
                    return null;
                }, ct).ConfigureAwait(false);
                break;

            case DismissMessage m:
                await HandleUserActionAsync(conn, "dismiss", m.UpdateKey, m.MessageId, u => { PolicyEngine.Dismiss(u, DateTimeOffset.UtcNow); return null; }, ct).ConfigureAwait(false);
                break;

            case UserInstallProgressMessage m:
                _logger.LogDebug("[{Key}] {Status}", m.UpdateKey, m.Status);
                if (m.StillRunningRequestId is { } stillRunning)
                {
                    await HandleStillRunningAsync(conn, m, stillRunning, ct).ConfigureAwait(false);
                    break;
                }
                // Phase and bytes (trays after 1.1.41; older ones send only the status line): only for the install the
                // service is waiting on from this very connection.
                // The same for the download of its installer ahead of the close prompt (RunUserPrefetchMessage).
                if (m.Phase is { } phase && Enum.IsDefined(phase)
                    && ((_pendingUserInstalls.TryGetValue(m.UpdateKey, out var installing) && installing.ConnectionId == conn.ConnectionId)
                        || _pendingUserPrefetches.Values.Any(w => w.ConnectionId == conn.ConnectionId && string.Equals(w.Key, m.UpdateKey, StringComparison.OrdinalIgnoreCase)))
                    && Get(m.UpdateKey) is { } target)
                    PublishProgress(m.UpdateKey, target.DisplayName, new InstallProgress(phase,
                        m.DownloadedBytes is >= 0 ? m.DownloadedBytes : null, m.DownloadTotalBytes is > 0 ? m.DownloadTotalBytes : null));
                if (m.RemovingInstall is { } removing
                    && ((_pendingUserInstalls.TryGetValue(m.UpdateKey, out var takingOver) && takingOver.ConnectionId == conn.ConnectionId)
                        || (_userInstallsUnderway.TryGetValue(m.UpdateKey, out var underway) && underway.ConnectionId == conn.ConnectionId)))
                    await RecordReinstallOwedAsync(m.UpdateKey, removing ? m.ReinstallOwed ?? new OwedReinstall() : null, ct).ConfigureAwait(false);
                break;

            case RequestSystemInstallMessage m:
                await HandleSystemInstallRequestAsync(conn, m, ct).ConfigureAwait(false);
                break;

            case AckMessage ack when ack.InReplyTo is not null && _pendingUserPrefetches.TryGetValue(ack.InReplyTo, out var asked) && asked.ConnectionId == conn.ConnectionId:
                asked.Acknowledged.TrySetResult(ack.Ok);
                if (!ack.Ok) asked.Result.TrySetResult(InstallerPrefetchResult.Skip(ack.Message ?? "the tray agent declined the download"));
                break;

            case UserPrefetchResultMessage m:
                if (m.InReplyTo is not null && _pendingUserPrefetches.TryGetValue(m.InReplyTo, out var downloaded) && downloaded.ConnectionId == conn.ConnectionId)
                {
                    downloaded.Acknowledged.TrySetResult(true);
                    downloaded.Result.TrySetResult(m.Result);
                }
                else _logger.LogDebug("Ignoring a late or unexpected download result for {Key} from {Client}", m.UpdateKey, conn);
                break;

            case UserInstallResultMessage m:
                await HandleUserInstallResultAsync(conn, m, ct).ConfigureAwait(false);
                break;

            case UserScanResultMessage m:
                if (m.ScanId is not null && _pendingUserScans.TryGetValue(m.ScanId, out var scan) && scan.ConnectionId == conn.ConnectionId) scan.Tcs.TrySetResult(m);
                else _logger.LogWarning("Unexpected scan result {ScanId} from {Client}", m.ScanId, conn);
                break;

            case UserPackageListResultMessage m:
                if (!string.IsNullOrEmpty(m.ListId) && _pendingUserPackageLists.TryGetValue(m.ListId, out var packages) && packages.ConnectionId == conn.ConnectionId) packages.Tcs.TrySetResult(m);
                else _logger.LogDebug("Ignoring a late or unexpected user package list {ListId} from {Client}", m.ListId, conn);
                break;

            case ProcessesClosedMessage m:
                foreach (var kv in _pendingCloses) { if (kv.Value.ConnectionId != conn.ConnectionId || kv.Value.Tcs.Task.IsCompleted) continue; kv.Value.Tcs.TrySetResult(m); }
                if (m.Declined) _logger.LogInformation("{Client} declined to close processes for {Key}", conn, m.UpdateKey);
                break;

            default:
                _logger.LogDebug("Ignoring {Type} from {Client}", message.GetType().Name, conn);
                break;
        }
    }

    private async Task HandleUserActionAsync(PipeClientConnection conn, string actionName, string key, string replyTo, Func<PendingUpdate, string?> action, CancellationToken ct)
    {
        string? error;
        await _policyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_state.Updates.TryGetValue(key, out var u) || !IsVisibleTo(u, conn)) error = "Unknown update";
            else
            {
                error = action(u);
                if (error is null)
                {
                    _logger.LogInformation("{Client} chose '{Action}' for {App}: state={State}, deferrals={Deferrals}/{Max}, deferred until={Until}", conn, actionName, u.DisplayName,
                        u.State, u.DeferralCount, u.MaxDeferrals == 0 ? "∞" : u.MaxDeferrals, u.DeferredUntilUtc?.ToLocalTime().ToString("g") ?? "-");
                    _store.Save(_settings.Current, _state);
                }
                else
                {
                    _logger.LogInformation("{Client} chose '{Action}' for {App} but it was rejected: {Reason}", conn, actionName, u.DisplayName, error);
                }
            }
        }
        finally { _policyLock.Release(); }

        await _pipe.SendAsync(conn, new AckMessage { InReplyTo = replyTo, Ok = error is null, Message = error }, ct).ConfigureAwait(false);
        await BroadcastStateAsync(ct).ConfigureAwait(false);
    }

    private static bool IsVisibleTo(PendingUpdate u, PipeClientConnection conn) =>
        u.Context == InstallContext.System || string.Equals(u.UserSid, conn.UserSid, StringComparison.OrdinalIgnoreCase);

    private bool IsOwner(PipeClientConnection conn, string key) =>
        _state.Updates.TryGetValue(key, out var u) && IsVisibleTo(u, conn);

    // =====================================================================================================================
    // Hand-over: a tray asks the service to install a package for all users (RequestSystemInstallMessage)
    // =====================================================================================================================

    /// <summary>How much longer the service waits for the tray once a hand-over has started: the SYSTEM install, its two probes and the tray's check afterwards.</summary>
    private static TimeSpan HandOverWait(AgentSettings settings) => TimeSpan.FromMinutes(Math.Max(1, settings.InstallTimeoutMinutes) + 15);

    /// <summary>How long the service still waits for the tray's result once the hand-over has answered: the tray only re-reads its version then.</summary>
    private static readonly TimeSpan AfterHandOverWait = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The winget ids the service may install for an update on a tray's behalf: the update's resolved id, its
    /// alternatives and the application's configured id(s). Pure, so the rule is testable. The resolved id of a per-user
    /// update came from a tray's scan, so being listed here is not enough: never an id merely because the tray named it.
    /// One that is not configured is confirmed by the service before it installs it (<see cref="WingetIdentity.RefuseAsync"/>).
    /// </summary>
    public static IReadOnlyList<string> SystemInstallCandidateIds(PendingUpdate update, AppPolicy? policy) =>
        WingetProvider.SplitIds(update.WingetId).Concat(WingetProvider.SplitIds(update.WingetIdAlternatives)).Concat(WingetProvider.SplitIds(policy?.WingetId))
            .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Why the service refuses to install a package for all users on a tray's behalf, or null when it may. Pure, so the
    /// rule is testable. Only for a user-context winget install the service is waiting for right now, from the very
    /// connection it sent the install to; at most once per pending install; only for one of the update's own winget ids
    /// (<see cref="SystemInstallCandidateIds"/>); and only with a well-formed package family name, because that goes
    /// into a PowerShell command line (<see cref="AppxPackageProbe.IsValidPackageFamilyName"/>).
    /// </summary>
    public static string? RefuseSystemInstall(bool installPending, bool requesterOwnsInstall, bool alreadyHandedOver,
        PendingUpdate? update, AppPolicy? policy, string? wingetId, string? packageFamilyName)
    {
        if (!installPending || update is null) return "no user-context install of this update is waiting for an answer";
        if (!requesterOwnsInstall) return "the install is not waiting for this agent";
        if (alreadyHandedOver) return "this install has already been handed to the service once";
        if (update.Context != InstallContext.User) return "only per-user installs are handed to the service";
        if (update.Source != UpdateSource.Winget) return "only winget installs are handed to the service";
        if (policy is null) return "the application is no longer configured";
        if (string.IsNullOrWhiteSpace(wingetId) || !SystemInstallCandidateIds(update, policy).Contains(wingetId.Trim(), StringComparer.OrdinalIgnoreCase))
            return $"'{wingetId}' is not one of this update's winget ids";
        if (!AppxPackageProbe.IsValidPackageFamilyName(packageFamilyName?.Trim())) return $"'{packageFamilyName}' is not a valid package family name";
        return null;
    }

    /// <summary>
    /// Why the package <paramref name="family"/> may not be installed for all users on behalf of <paramref name="userSid"/>, or
    /// null when it may: the hand-over exists to update an MSIX package that user has, so the probe before the install must
    /// show it installed for exactly that user. A probe without an answer is a refusal. Pure, so the rule is testable.
    /// </summary>
    public static string? RefuseUnregisteredFamily(AppxProbeResult before, string? userSid, string family)
    {
        if (before.Failure is { } failure) return $"the registrations of the package family '{family}' could not be read ({failure})";
        return before.Packages.Any(p => (p.PackageFamilyName is null || string.Equals(p.PackageFamilyName, family, StringComparison.OrdinalIgnoreCase))
                && p.Users.Any(u => string.Equals(u.Sid, userSid, StringComparison.OrdinalIgnoreCase) && u.InstallState.StartsWith("Installed", StringComparison.OrdinalIgnoreCase)))
            ? null
            : $"the package family '{family}' is not installed for this user";
    }

    /// <summary>
    /// The service's summary of a hand-over: winget's outcome, then the family's packages after and before the install.
    /// Pure, so the format is testable. This text reaches the cloud inside the tray's install result, so what matters most
    /// (the exit code and the state afterwards) comes first.
    /// </summary>
    public static string DescribeSystemInstall(InstallResult install, AppxProbeResult before, AppxProbeResult after)
    {
        var outcome = install.Success
            ? $"winget install for all users: exit 0x{install.ExitCode:X8}{(install.RebootRequired ? ", restart required" : string.Empty)}"
            : $"winget install for all users failed: {WingetProvider.Bound(install.Message, 300) ?? $"exit 0x{install.ExitCode:X8}"}";
        return $"{outcome}; after: {after.Summarize()}; before: {before.Summarize()}";
    }

    /// <summary>
    /// Handles <see cref="RequestSystemInstallMessage"/>: refuses it (<see cref="RefuseSystemInstall"/>) with a
    /// <see cref="SystemInstallResultMessage"/>, or acknowledges it and runs the install on a background task. Never
    /// takes the install lock: the <see cref="InstallAsync"/> waiting for this very tray holds it. Instead its timeout
    /// is pushed out for as long as the SYSTEM install may take.
    /// </summary>
    private async Task HandleSystemInstallRequestAsync(PipeClientConnection conn, RequestSystemInstallMessage m, CancellationToken ct)
    {
        var settings = _settings.Current;
        var key = m.UpdateKey ?? string.Empty;
        // Waiting for it on the connection it was asked for on, or on the one the agent came back with in the middle of it.
        var connectionId = _pendingUserInstalls.TryGetValue(key, out var waiting) ? waiting.ConnectionId
            : _userInstallsUnderway.TryGetValue(key, out var goingOn) ? goingOn.ConnectionId : null;
        var pending = connectionId is not null;
        var owns = connectionId == conn.ConnectionId && IsOwner(conn, key);
        var update = Get(key);
        var policy = update is null ? null : settings.Apps.FirstOrDefault(a => a.AppId.Equals(update.AppId, StringComparison.OrdinalIgnoreCase));
        var refusal = RefuseSystemInstall(pending, owns, _systemHandOvers.ContainsKey(key) || _systemHandOversRunning.ContainsKey(key),
            update, policy, m.WingetId, m.PackageFamilyName);
        if (refusal is null && !_systemHandOvers.TryAdd(key, 0)) refusal = "this install has already been handed to the service once";
        if (refusal is null && !_systemHandOversRunning.TryAdd(key, 0))
        {
            _systemHandOvers.TryRemove(key, out _);
            refusal = "an install for all users of this update is still running";
        }

        _logger.LogInformation("{Client} asked the service to install '{WingetId}' (package family {Family}, user package {Version}{Msix}) for all users for {Key}{Refusal}",
            conn, m.WingetId, m.PackageFamilyName, m.UserPackageVersion ?? "unknown", m.MsixInstaller ? ", its MSIX installer" : "", key, refusal is null ? "" : $"; refused: {refusal}");
        if (refusal is not null)
        {
            await _pipe.SendAsync(conn, new SystemInstallResultMessage
            {
                InReplyTo = m.MessageId,
                UpdateKey = key,
                Ok = false,
                Message = $"the service refused: {refusal}",
                ExitCode = WingetOutputParser.ExitNoApplicableInstaller,
            }, ct).ConfigureAwait(false);
            return;
        }

        ExtendUserInstallTimeout(key, HandOverWait(settings));
        await _pipe.SendAsync(conn, new AckMessage { InReplyTo = m.MessageId, Ok = true, Message = "Installing for all users" }, ct).ConfigureAwait(false);
        var request = new SystemInstallHandOverRequest(key, m.WingetId.Trim(), m.PackageFamilyName.Trim(), m.UserPackageVersion, m.MsixInstaller);
        _ = Task.Run(() => RunSystemInstallHandOverAsync(conn, m.MessageId, request, update!.Clone(), policy!, settings), CancellationToken.None);
    }

    /// <summary>
    /// The hand-over's work, as SYSTEM: the last checks that need winget and the package registrations
    /// (<see cref="WingetIdentity.RefuseAsync"/>, <see cref="RefuseUnregisteredFamily"/>), the unscoped <c>winget install</c>
    /// (<see cref="WingetProvider.InstallForAllUsersAsync"/>), the registrations after, and the answer to the tray,
    /// whose install result carries the summary to the cloud. Every step is logged at Information.
    /// </summary>
    private async Task RunSystemInstallHandOverAsync(PipeClientConnection conn, string requestId, SystemInstallHandOverRequest request,
        PendingUpdate update, AppPolicy policy, AgentSettings settings)
    {
        // A pool thread that is still impersonating a pipe client must not start an installer.
        ImpersonationGuard.RevertIfImpersonating(_logger, $"install for all users of {update.DisplayName}");
        SystemInstallResultMessage reply;
        try { reply = await ExecuteSystemInstallAsync(conn, requestId, request, update, policy, settings).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The install for all users of {App} for {Client} failed", update.DisplayName, conn);
            reply = new SystemInstallResultMessage { InReplyTo = requestId, UpdateKey = request.UpdateKey, Ok = false, Message = $"the service failed: {ex.Message}", ExitCode = -1 };
        }
        finally
        {
            // The tray agent went away meanwhile and will not report this install: a check from now on finds what it did.
            try { if (await RestartInterruptionAsync(request.UpdateKey, () => _systemHandOversRunning.TryRemove(request.UpdateKey, out _)).ConfigureAwait(false)) RequestScan(); }
            catch (Exception ex) { _logger.LogWarning(ex, "{App}: could not note the end of the install for all users", update.DisplayName); }
            _systemHandOversRunning.TryRemove(request.UpdateKey, out _);
            // The tray still re-reads its own version before it answers.
            ExtendUserInstallTimeout(request.UpdateKey, AfterHandOverWait);
        }

        if (!await _pipe.SendAsync(conn, reply, CancellationToken.None).ConfigureAwait(false))
            _logger.LogWarning("{App}: the result of the install for all users could not be sent to {Client} (disconnected)", update.DisplayName, conn);
    }

    /// <summary>The steps of <see cref="RunSystemInstallHandOverAsync"/> up to the answer to the tray; what they throw is answered by the caller.</summary>
    private async Task<SystemInstallResultMessage> ExecuteSystemInstallAsync(PipeClientConnection conn, string requestId, SystemInstallHandOverRequest request,
        PendingUpdate update, AppPolicy policy, AgentSettings settings)
    {
        _logger.LogInformation("{App} ({AppId}): installing '{WingetId}' for all users for {Client} (user {Sid})", update.DisplayName, update.AppId,
            request.WingetId, conn, update.UserSid);
        var options = ProviderOptions.From(settings);
        var refusal = await WingetIdentity.RefuseAsync(policy, request.WingetId,
            string.IsNullOrWhiteSpace(update.WingetSourceName) ? policy.WingetSourceName : update.WingetSourceName, options.WingetGlobalArgs,
            (arguments, ct) => WingetLocator.Find(_logger, isSystem: true, options.WingetPath) is { } winget
                ? ProcessRunner.RunAsync(_logger, winget, arguments, TimeSpan.FromSeconds(60), ct: ct)
                : Task.FromResult(new ProcessRunResult(-1, string.Empty, string.Empty, StartFailure: "winget.exe was not found")),
            CancellationToken.None).ConfigureAwait(false);
        var before = refusal is null
            ? await AppxPackageProbe.RunAsync(_logger, request.PackageFamilyName, CancellationToken.None).ConfigureAwait(false)
            : AppxProbeResult.Failed("not looked up");
        refusal ??= RefuseUnregisteredFamily(before, update.UserSid, request.PackageFamilyName);
        if (refusal is not null)
        {
            _logger.LogWarning("{App}: not installing '{WingetId}' for all users for {Client}; refused: {Refusal}", update.DisplayName, request.WingetId, conn, refusal);
            return new SystemInstallResultMessage
            {
                InReplyTo = requestId,
                UpdateKey = request.UpdateKey,
                Ok = false,
                Message = $"the service refused: {refusal}",
                ExitCode = WingetOutputParser.ExitNoApplicableInstaller,
            };
        }
        _logger.LogInformation("{App}: package family {Family} before the install for all users: {Packages}", update.DisplayName, request.PackageFamilyName, before.Summarize());

        if (_wingetDownloader is not null) await _wingetDownloader.EnsureAppliedAsync(settings, CancellationToken.None).ConfigureAwait(false);
        var provider = new WingetProvider(_loggerFactory.CreateLogger<WingetProvider>(), options) { WingetPathOverride = options.WingetPath };
        // The tray waits for this answer meanwhile, so the service reports the install's progress under its key.
        using var tracker = new InstallProgressTracker(p => PublishProgress(request.UpdateKey, update.DisplayName, p),
            _loggerFactory.CreateLogger<InstallProgressTracker>(), InstallProgressTracker.CreateContentLengthResolver(options.ProxyUrl),
            wingetId: request.WingetId, version: update.AvailableVersion, deliveryOptimization: _wingetDownloader?.WinInetInEffect != true);
        var progress = new LineProgress(line => { _logger.LogDebug("[{App}] {Line}", update.DisplayName, line); tracker.Report(line); });
        InstallResult install;
        try { install = await provider.InstallForAllUsersAsync(policy, update, request.WingetId, progress, CancellationToken.None, request.MsixInstaller).ConfigureAwait(false); }
        catch (Exception ex) { install = InstallResult.Fail(ex.Message); _logger.LogError(ex, "The install for all users of {App} threw", update.DisplayName); }

        var after = await AppxPackageProbe.RunAsync(_logger, request.PackageFamilyName, CancellationToken.None).ConfigureAwait(false);
        _logger.LogInformation("{App}: package family {Family} after the install for all users: {Packages}", update.DisplayName, request.PackageFamilyName, after.Summarize());

        var summary = DescribeSystemInstall(install, before, after);
        _logger.LogInformation("{App}: install for all users for {Client}: ok={Ok}, machine package {Machine}; {Summary}", update.DisplayName, conn,
            install.Success, after.HighestVersion ?? "unknown", summary);
        return new SystemInstallResultMessage
        {
            InReplyTo = requestId,
            UpdateKey = request.UpdateKey,
            Ok = install.Success,
            Message = summary,
            ExitCode = install.ExitCode,
            MachinePackageVersion = after.HighestVersion,
        };
    }

    /// <summary>Restarts the timeout of the user-context install the service waits for, if it is still waiting.</summary>
    private void ExtendUserInstallTimeout(string key, TimeSpan from)
    {
        if (!_userInstallTimeouts.TryGetValue(key, out var timeout)) return;
        try { timeout.CancelAfter(from); }
        catch (ObjectDisposedException) { /* the install has just finished */ }
    }

    /// <summary>
    /// The cloud event text of a successful install: "{App} installed[ in {duration}][ (reboot required)]", followed by the provider's
    /// message unless that is only the generic "Installed successfully..." - a hand-over to SYSTEM, for one, says there
    /// how the install went and what the package registrations were, and the event is the only place that reaches the
    /// cloud. An install that finishes when the application next starts reads
    /// "{App} {version} installed[ in {duration}]; finishes when {App} is next started" instead. Pure, so the format is testable.
    /// </summary>
    public static string InstallSucceededEventText(string displayName, InstallResult result, TimeSpan? duration = null, string? targetVersion = null)
    {
        // "Adobe Acrobat Reader installed in 3 min 27 s": the duration when the install was timed.
        var took = duration is { } d ? $" in {InstallHistory.FormatDuration(d)}" : "";
        // The provider's message only repeats this, and the version it read back is the old one, still registered.
        if (result.AppRestartPending)
            return $"{displayName}{(string.IsNullOrWhiteSpace(targetVersion) ? "" : " " + targetVersion)} installed{took}; finishes when {displayName} is next started";
        // A partial upgrade: the version reached, and that the target is still to come.
        if (result.PartialUpgrade && !string.IsNullOrWhiteSpace(result.InstalledVersion))
            return $"{displayName} {result.InstalledVersion} installed{took}{(string.IsNullOrWhiteSpace(targetVersion) ? "" : $"; {targetVersion} still pending")}: {result.Message?.Trim()}".TrimEnd(' ', ':');
        var text = $"{displayName} installed{took}{(result.RebootRequired ? " (reboot required)" : "")}";
        var detail = result.Message?.Trim();
        return string.IsNullOrEmpty(detail) || detail.StartsWith("Installed successfully", StringComparison.OrdinalIgnoreCase)
            ? text
            : $"{text}: {detail}";
    }

    /// <summary>
    /// The sentence the "installed" toast adds after "X 1.2 was installed successfully.": what is still to happen before the
    /// new version runs, or null when nothing is. Pure, so the wording is testable.
    /// </summary>
    /// <param name="reinstalled">The application was missing before this install (<see cref="PendingUpdate.ReinstallOwed"/>).</param>
    public static string? InstalledNotificationNote(PendingUpdate u, InstallResult result, bool reinstalled = false) =>
        result.RebootRequired ? "A restart is required to finish the update."
        : result.AppRestartPending ? $"Restart {(string.IsNullOrWhiteSpace(u.DisplayName) ? u.AppId : u.DisplayName)} to finish the update."
        : result.PartialUpgrade && reinstalled && !string.IsNullOrWhiteSpace(u.AvailableVersion) ? $"{u.AvailableVersion} stays pending."
        : result.PartialUpgrade && !string.IsNullOrWhiteSpace(u.AvailableVersion) ? $"{u.AvailableVersion} is not available with this install's installer type yet; it stays pending."
        : null;

    private StateMessage BuildState(PipeClientConnection conn)
    {
        var s = _settings.Current;
        var cloud = CloudStatusSource?.Invoke();
        var enabled = s.Apps.Where(a => a.Enabled).ToList();
        // The configuration is fleet-wide; the tray's list is about the device in front of this user - machine-wide
        // installs count for everyone, per-user installs only for the user on the other end of this connection. The
        // admin console is the opposite: it is looking at the policy, so it gets everything that is enabled.
        var monitored = conn.Kind == IpcClientKind.Admin
            ? MonitoredAppFilter.All(enabled)
            : MonitoredAppFilter.Relevant(enabled, _state.AppPresence.Values, conn.UserSid);
        return new StateMessage
        {
            // Installed updates are kept internally (post-install grace, retention) but are no longer shown to users or admins.
            Updates = _state.Updates.Values.Where(u => IsVisibleTo(u, conn) && u.IsActive).OrderBy(u => u.DisplayName).Select(ForClient).ToList(),
            LastScanUtc = _state.LastScanUtc,
            NextScanUtc = _state.NextScanUtc,
            ScanInProgress = _scanInProgress,
            ServiceVersion = ServiceVersion,
            Settings = new SettingsSummary
            {
                ScanIntervalMinutes = s.ScanIntervalMinutes,
                NotificationIntervalMinutes = s.NotificationIntervalMinutes,
                NotificationMode = s.NotificationMode,
                WingetEnabled = s.WingetEnabled,
                WebSourcesEnabled = s.WebSourcesEnabled,
                NotificationsEnabled = s.NotificationsEnabled,
                LogDirectory = s.LogDirectory,
                LogLevel = s.LogLevel,
                MonitoredAppCount = monitored.Count,
                MonitoredApps = monitored,
                ConfiguredAppCount = enabled.Count,
                LoadedAtUtc = s.LoadedAtUtc,
                Prerequisites = _prerequisiteStatus?.Clone(),
                CloudConfigured = !string.IsNullOrWhiteSpace(s.CloudServerUrl),
                CloudEnrolled = cloud?.DeviceId is not null,
                OrganizationName = string.IsNullOrWhiteSpace(cloud?.OrganizationName) ? null : cloud!.OrganizationName,
            },
            AgentUpdate = AgentUpdateState(),
            // Same visibility as the updates: machine-wide installs for everyone, per-user ones for their own user.
            RecentInstalls = InstallHistory.VisibleTo(_state.InstallHistory, conn.UserSid),
        };
    }

    /// <summary>
    /// The copy of a tracked update a client gets: with the running install's phase and download counts laid over it,
    /// and, for every update (queued ones too, so a card can say "usually about 4 minutes" before it starts), how long
    /// its install has usually taken on this device.
    /// </summary>
    private PendingUpdate ForClient(PendingUpdate u)
    {
        var copy = u.Clone();
        copy.ExpectedInstallSeconds = InstallHistory.ExpectedSeconds(_state.InstallHistory, copy);
        _progress.Apply(copy);
        return copy;
    }

    /// <summary>
    /// The self-updater's last outcome for the state snapshot, or null when this process has no updater (the CLI
    /// entry points). An install this coordinator has accepted but not started yet counts as "in progress", so the
    /// tray's banner does not blink between the request and the download. A check does not: nothing is replaced.
    /// </summary>
    private AgentUpdateStatus? AgentUpdateState()
    {
        var status = SelfUpdater?.Status;
        if (status is not null && _agentUpdateInstallRunning == 1) status.InProgress = true;
        return status;
    }

    /// <summary>
    /// Sends every client its state. Never throws: it only tells the clients what has already happened, and a failure here
    /// must not end the install or the scan that called it (they get the next one, a minute later at the latest).
    /// </summary>
    public async Task BroadcastStateAsync(CancellationToken ct)
    {
        try { await _pipe.BroadcastAsync(StateFor, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* stopping; the caller's next wait says so */ }
        catch (Exception ex) { _logger.LogWarning(ex, "Broadcasting the state failed"); }
    }

    /// <summary>The state for one client, or null when it could not be built: the other clients still get theirs.</summary>
    private StateMessage? StateFor(PipeClientConnection conn)
    {
        try { return BuildState(conn); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Building the state for {Client} failed", conn);
            return null;
        }
    }

    // =====================================================================================================================
    // helpers
    // =====================================================================================================================

    private PendingUpdate? Get(string key) => _state.Updates.TryGetValue(key, out var u) ? u : null;

    private async Task MutateAsync(string key, Action<PendingUpdate> mutate, CancellationToken ct)
    {
        await _policyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state.Updates.TryGetValue(key, out var u)) { mutate(u); _store.Save(_settings.Current, _state); }
        }
        finally { _policyLock.Release(); }
        await BroadcastStateAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Records the end of an install attempt: takes the history entry from the tracked update (before
    /// <paramref name="mutate"/> marks it installed or failed), prepends it to the persisted history, applies the
    /// mutation, and saves both in one go under the policy lock. When the update is no longer tracked (pruned while
    /// the install ran) the entry is made from <paramref name="fallback"/>, since the install did happen.
    /// </summary>
    private async Task<InstallHistoryEntry> FinishAsync(string key, PendingUpdate fallback, Action<PendingUpdate> mutate,
        Func<PendingUpdate, InstallHistoryEntry> entryFor, CancellationToken ct)
    {
        InstallHistoryEntry entry;
        await _policyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var u = Get(key);
            entry = entryFor(u ?? fallback);
            _state.InstallHistory = InstallHistory.Append(_state.InstallHistory, entry);
            if (u is not null) mutate(u);
            _store.Save(_settings.Current, _state);
        }
        finally { _policyLock.Release(); }
        await BroadcastStateAsync(ct).ConfigureAwait(false);
        return entry;
    }

    /// <summary>Forgets a tracked update (its card disappears from the tray with the broadcast).</summary>
    private async Task RemoveAsync(string key, CancellationToken ct)
    {
        await _policyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var prefetchedBefore = PrefetchedInstallers();
            // On a copy, see ServiceState.Updates.
            var tracked = new Dictionary<string, PendingUpdate>(_state.Updates, StringComparer.OrdinalIgnoreCase);
            if (tracked.Remove(key))
            {
                _state.Updates = tracked;
                DeleteStalePrefetches(prefetchedBefore, DateTimeOffset.UtcNow);
                _store.Save(_settings.Current, _state);
            }
        }
        finally { _policyLock.Release(); }
        await BroadcastStateAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The tray agent to talk to for a user: the most recently connected client with that SID (a restarted agent supersedes a stale one).</summary>
    private PipeClientConnection? ClientFor(string? sid) =>
        sid is null ? null : _pipe.Clients.Where(c => c.IsTray && string.Equals(c.UserSid, sid, StringComparison.OrdinalIgnoreCase)).OrderByDescending(c => c.ConnectedUtc).FirstOrDefault();

    /// <summary>The session(s) the processes of <paramref name="u"/> are looked for in; false when its user has no tray agent (<see cref="PolicyEngine.TryGetProcessScope"/>).</summary>
    private bool TryGetProcessScope(PendingUpdate u, out int? sessionId) =>
        PolicyEngine.TryGetProcessScope(u, u.Context == InstallContext.User ? ClientFor(u.UserSid)?.SessionId : null, out sessionId);

    public void EnsureTrayAgents() => _trayLauncher.EnsureRunning(_settings.Current);

    public Prerequisites.PrerequisiteStatus? PrerequisiteStatus => _prerequisiteStatus;

    /// <summary>
    /// Supplies the current cloud status for the state snapshot sent to tray agents. Set by the cloud sync service,
    /// which depends on this coordinator (so the coordinator cannot depend on it). Null when the service is not
    /// running with cloud support, e.g. in the CLI modes.
    /// </summary>
    public Func<Arkimentum.AppMonitor.Cloud.CloudStatus?>? CloudStatusSource { get; set; }

    /// <summary>
    /// Pulls the organization configuration before a scan a user asked for, so "Check now" in the tray sees what an
    /// administrator has just published instead of waiting for the next sync. Set by the cloud sync service for the
    /// same reason as <see cref="CloudStatusSource"/>; null without cloud support. A failure is logged and the scan
    /// proceeds with the cached configuration.
    /// </summary>
    public Func<CancellationToken, Task>? ConfigRefresh { get; set; }

    /// <summary>
    /// Whether Windows Installer is busy with an installation right now, asked at every install turn before anything is
    /// closed or started (see <see cref="WaitForWindowsInstallerAsync"/>). Settable so the turn can be driven without a
    /// real <c>Global\_MSIExecute</c> mutex.
    /// </summary>
    public Func<bool> WindowsInstallerBusy { get; set; } = WindowsInstallerActivity.IsInstallInProgress;

    /// <summary>The pause between two looks at Windows Installer. Settable so the wait can be driven without its fifteen minutes.</summary>
    public Func<TimeSpan, CancellationToken, Task> WindowsInstallerDelay { get; set; } = Task.Delay;

    /// <summary>
    /// The time the policy tick, the install turn and the heartbeat go by. Settable so a night of sleep can pass in a test; a
    /// forced close is the only thing that depends on more than the current moment.
    /// </summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    // =====================================================================================================================
    // Agent self-update on request (tray "Check for updates"/"Update now", admin console "Update agent")
    // =====================================================================================================================

    /// <summary>
    /// The self-updater, handed over by the cloud sync service for the same reason as <see cref="CloudStatusSource"/>:
    /// the updater takes this coordinator in its constructor, so it cannot be injected here. Null in the CLI entry
    /// points, where a client-initiated update is refused.
    /// </summary>
    public IAgentSelfUpdate? SelfUpdater { get; set; }

    // =====================================================================================================================
    // Agent updates before application scans
    // =====================================================================================================================

    /// <summary>
    /// How long after the start the first scan waits for the first scheduled agent update check. Only a safety net:
    /// the cloud sync loop runs that check about ten seconds after the start (<see cref="AgentUpdateCheckSettled"/>).
    /// </summary>
    public static readonly TimeSpan FirstAgentCheckWait = TimeSpan.FromMinutes(10);

    private DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
    private volatile bool _firstAgentCheckSettled;
    /// <summary>What the agent updater is doing while it holds the scan lock, for the log line of a postponed scan.</summary>
    private volatile string? _agentUpdateActivity;

    /// <summary>True after the start until the first agent update check has concluded, for at most <see cref="FirstAgentCheckWait"/>.</summary>
    public bool FirstAgentCheckPending => !_firstAgentCheckSettled && DateTimeOffset.UtcNow - _startedUtc < FirstAgentCheckWait;

    /// <summary>
    /// Called by the cloud sync loop once its first scheduled agent update check has concluded. A check that could not
    /// read the feed (the network is often not up yet right after boot) does not count; it is tried again shortly.
    /// </summary>
    public void AgentUpdateCheckSettled()
    {
        if (_firstAgentCheckSettled) return;
        _firstAgentCheckSettled = true;
        _logger.LogDebug("First agent update check settled {Elapsed:F0}s after the start", (DateTimeOffset.UtcNow - _startedUtc).TotalSeconds);
    }

    /// <summary>
    /// Runs an agent update check or update while no scan runs: waits for a running scan to finish and keeps new
    /// scans out until <paramref name="work"/> is done. Agent and application updates are never looked for at once.
    /// </summary>
    public async Task<T> ExclusiveOfScansAsync<T>(string activity, Func<Task<T>> work, CancellationToken ct)
    {
        if (!await _scanLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            _logger.LogInformation("{Activity}: waiting for the running scan to finish", activity);
            await _scanLock.WaitAsync(ct).ConfigureAwait(false);
        }
        _agentUpdateActivity = activity;
        try { return await work().ConfigureAwait(false); }
        finally
        {
            _agentUpdateActivity = null;
            _scanLock.Release();
        }
    }

    /// <summary>Why a scan that is due must wait now, or null when it may run (see <see cref="ScanHold"/>).</summary>
    public string? ScanHoldReason()
    {
        var now = DateTimeOffset.UtcNow;
        var updater = SelfUpdater;
        return ScanHold(updater is not null, _agentUpdateActivity, updater?.ReplacementUnderway(now), _firstAgentCheckSettled, now - _startedUtc);
    }

    /// <summary>
    /// Pure rule for <see cref="ScanHoldReason"/>: a scan waits while an agent update check or update runs, while a
    /// downloaded agent release replaces the service (the scan resumes in the restarted service), and after the start
    /// until the first agent update check is over (at most <see cref="FirstAgentCheckWait"/>), so a device that is
    /// behind updates the agent first and looks for application updates with the new one.
    /// </summary>
    public static string? ScanHold(bool updaterAvailable, string? agentUpdateActivity, string? replacementUnderway, bool firstAgentCheckSettled, TimeSpan sinceStart) =>
        !updaterAvailable ? null
        : replacementUnderway is not null ? replacementUnderway + "; application scans resume after the restart"
        : agentUpdateActivity is not null ? agentUpdateActivity
        : !firstAgentCheckSettled && sinceStart < FirstAgentCheckWait ? "waiting for the agent update check that runs at start"
        : null;

    /// <summary>Why the policy tick (installs, prompts, notifications) must wait now, or null (see <see cref="PolicyHold"/>).</summary>
    private string? PolicyHoldReason()
    {
        var now = DateTimeOffset.UtcNow;
        var updater = SelfUpdater;
        return PolicyHold(updater is not null, updater?.ReplacementUnderway(now), _firstAgentCheckSettled, now - _startedUtc);
    }

    /// <summary>
    /// Pure rule for <see cref="PolicyHoldReason"/>: nothing new starts while the agent replaces itself, nor after the
    /// start until the first agent update check is over (at most <see cref="FirstAgentCheckWait"/>). Updates found
    /// before the device was switched off are still queued in the state file, and installed at once they kept the
    /// agent from updating itself (it does not replace itself during an install). A running check alone does not hold
    /// the tick; a newer release it finds holds it from the download on (<paramref name="replacementUnderway"/>).
    /// </summary>
    public static string? PolicyHold(bool updaterAvailable, string? replacementUnderway, bool firstAgentCheckSettled, TimeSpan sinceStart) =>
        !updaterAvailable ? null
        : replacementUnderway is not null ? replacementUnderway
        : !firstAgentCheckSettled && sinceStart < FirstAgentCheckWait ? "waiting for the agent update check that runs at start"
        : null;

    /// <summary>1 while a client-initiated check or update is running; a second request is refused rather than queued.</summary>
    private int _agentUpdateRequestRunning;

    /// <summary>1 from the moment a client-initiated install is accepted until it has finished (or failed).</summary>
    private int _agentUpdateInstallRunning;

    /// <summary>
    /// Why a client-initiated agent update is refused, or null when it may run. Pure, so the rules are testable and
    /// the tray and the admin console get exactly the same answer. The agent replaces its own binaries as SYSTEM, so
    /// an administrator who turned <c>AgentAutoUpdate</c> off (Intune or an RMM owns the binaries) must not be
    /// overruled from a client, and nothing may run while an application install (<see cref="RunningInstall"/>, named in
    /// the answer) or another agent update is going on.
    /// </summary>
    public static string? RefuseAgentUpdate(bool updaterAvailable, bool autoUpdateEnabled, string? runningInstall, bool agentUpdateRunning) =>
        !updaterAvailable ? "Agent updates are not available in this mode"
        : !autoUpdateEnabled ? "Agent updates are disabled by policy"
        : runningInstall is not null ? $"{runningInstall} is being installed; try the agent update again when it has finished"
        : agentUpdateRunning ? "An agent update is already running"
        : null;

    /// <summary>The acknowledgement a client gets for an outcome: what happened, in one line the UI can show as it is.</summary>
    public static (bool Ok, string Message) DescribeAgentUpdate(AgentUpdateOutcome outcome, bool checkOnly)
    {
        var offered = outcome.Manifest?.Version ?? "?";
        return outcome.Action switch
        {
            AgentUpdateAction.UpToDate => (true, $"Up to date: {ServiceVersion}"),
            AgentUpdateAction.UpdateAvailable => checkOnly
                ? (true, $"Update {offered} available")
                : (true, $"Updating to {offered} - the agent will restart"),
            AgentUpdateAction.Launched => (true, $"Updating to {offered} - the agent will restart"),
            AgentUpdateAction.WouldLaunch => (true, $"Verified {offered}; the installer is not started in testing mode"),
            // Pinned or on another channel is a deliberate configuration, not a failure: say so without an error.
            AgentUpdateAction.PinnedByTargetVersion or AgentUpdateAction.ChannelMismatch => (true, outcome.Reason),
            AgentUpdateAction.NoManifest => (false, "Check failed: " + outcome.Reason),
            AgentUpdateAction.Failed => (false, "Update failed: " + outcome.Reason),
            _ => (false, outcome.Reason),
        };
    }

    /// <summary>
    /// Handles <see cref="UpdateAgentMessage"/>: refuses it outright, or runs the check (and the update) on a
    /// background task so the pipe's read loop stays free while the feed is read and the package downloaded.
    /// </summary>
    private async Task HandleAgentUpdateRequestAsync(PipeClientConnection conn, UpdateAgentMessage message, CancellationToken ct)
    {
        var updater = SelfUpdater;
        var refusal = RefuseAgentUpdate(updater is not null, _settings.Current.AgentAutoUpdate, RunningInstall,
            _agentUpdateRequestRunning == 1 || updater?.Status.InProgress == true);
        _logger.LogInformation("{Client} asked the agent to {Kind}{Refusal}", conn,
            message.CheckOnly ? "check for a newer release" : "update itself",
            refusal is null ? "" : $"; refused: {refusal}");
        if (refusal is not null || updater is null)
        {
            await _pipe.SendAsync(conn, new AckMessage { InReplyTo = message.MessageId, Ok = false, Message = refusal }, ct).ConfigureAwait(false);
            return;
        }

        if (Interlocked.Exchange(ref _agentUpdateRequestRunning, 1) == 1)
        {
            await _pipe.SendAsync(conn, new AckMessage { InReplyTo = message.MessageId, Ok = false, Message = "An agent update is already running" }, ct).ConfigureAwait(false);
            return;
        }
        _ = Task.Run(() => RunAgentUpdateRequestAsync(conn, message, updater, conn.ToString()), CancellationToken.None);
    }

    private async Task RunAgentUpdateRequestAsync(PipeClientConnection conn, UpdateAgentMessage message, IAgentSelfUpdate updater, string requestedBy)
    {
        var reason = $"requested by {requestedBy}";
        try
        {
            var outcome = await updater.CheckAsync(reason, null, CancellationToken.None).ConfigureAwait(false);
            var installing = !message.CheckOnly && outcome.Action == AgentUpdateAction.UpdateAvailable;
            if (installing) Interlocked.Exchange(ref _agentUpdateInstallRunning, 1);

            var (ok, text) = DescribeAgentUpdate(outcome, message.CheckOnly);
            await _pipe.SendAsync(conn, new AckMessage { InReplyTo = message.MessageId, Ok = ok, Message = text }, CancellationToken.None).ConfigureAwait(false);
            // Every tray should see the result of the check, not just the one that asked for it.
            await BroadcastStateAsync(CancellationToken.None).ConfigureAwait(false);

            if (!installing) return;
            var applied = await updater.UpdateAsync(reason, null, CancellationToken.None).ConfigureAwait(false);
            _logger.LogInformation("Agent update {Reason}: {Outcome}", reason, applied);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The agent update {Reason} failed", reason);
            await _pipe.SendAsync(conn, new AckMessage { InReplyTo = message.MessageId, Ok = false, Message = "Check failed: " + ex.Message }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _agentUpdateRequestRunning, 0);
            Interlocked.Exchange(ref _agentUpdateInstallRunning, 0);
            // A launched update leaves InProgress up (the updater keeps it up until the service restarts); a failed
            // one clears it here.
            await BroadcastStateAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>LastAction values <see cref="Prerequisites.PrerequisiteManager.EnsureAsync"/> sets when it did NOT repair anything.</summary>
    private static readonly HashSet<string> SkippedRepairActions = new(StringComparer.Ordinal)
    {
        "Nothing to repair",
        "winget source disabled; prerequisite not installed",
        "Automatic prerequisite installation is disabled (AutoInstallPrerequisites=0)",
        "Cannot install prerequisites without administrative rights",
    };

    /// <summary>
    /// The text of a prerequisite repair event: "Repaired with …: winget 1.30.300 available", or for a failed repair
    /// "Repair failed: winget 1.30.300 available - &lt;reason&gt;". A blank reason is never written as a dangling " -" (an
    /// H-PARALLELSVM event of 2026-11-17 read "Repair failed: winget 1.30.300 available -"). Pure.
    /// </summary>
    public static string PrerequisiteEventText(string action, string summary, string? error) =>
        string.IsNullOrWhiteSpace(error) ? $"{action}: {summary}" : $"{action}: {summary} - {error.Trim()}";

    /// <summary>
    /// Checks the winget prerequisite and repairs it (as SYSTEM) when allowed. <paramref name="force"/> repairs even when
    /// auto-install is disabled (used by the admin console's explicit request).
    /// </summary>
    public async Task<Prerequisites.PrerequisiteStatus> EnsurePrerequisitesAsync(string reason, bool force, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _prerequisiteRepairRunning, 1) == 1)
        {
            _logger.LogDebug("Prerequisite check already running; ignoring request ({Reason})", reason);
            return _prerequisiteStatus ?? new Prerequisites.PrerequisiteStatus { RepairInProgress = true };
        }
        try
        {
            _logger.LogInformation("Prerequisite check ({Reason})", reason);
            if (_prerequisiteStatus is not null) { _prerequisiteStatus.RepairInProgress = true; await BroadcastStateAsync(ct).ConfigureAwait(false); }
            var settings = _settings.Reload();
            var status = await _prerequisites.EnsureAsync(settings, IsRunningAsSystem, ct, force).ConfigureAwait(false);
            _prerequisiteStatus = status;
            if (status.IsHealthy) Providers.WingetLocator.ResetCache();
            if (status.LastAction is { } action && !SkippedRepairActions.Contains(action))
                RecordEvent(ReportedEventKind.PrerequisiteRepaired, null,
                    PrerequisiteEventText(action, status.Summary, status.LastError), toVersion: status.WingetVersion);
            return status;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Prerequisite check failed");
            _prerequisiteStatus = new Prerequisites.PrerequisiteStatus { CheckedUtc = DateTimeOffset.UtcNow, LastError = ex.Message };
            return _prerequisiteStatus;
        }
        finally
        {
            Interlocked.Exchange(ref _prerequisiteRepairRunning, 0);
            if (_prerequisiteStatus is not null) _prerequisiteStatus.RepairInProgress = false;
            await BroadcastStateAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _heartbeatTimer?.Dispose();
        _pipe.MessageReceived -= OnMessageAsync;
        _pipe.ClientConnected -= OnClientConnectedAsync;
        _pipe.ClientDisconnected -= OnClientDisconnectedAsync;
        _settings.Changed -= OnSettingsChanged;
        // Disposed twice when the service stops (Program and the host's container), and also in the command-line modes,
        // which never loaded the state (or loaded it only to report it): saving there would replace the running service's.
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _initialized) _store.Save(_settings.Current, _state);
        await Task.CompletedTask;
    }
}

internal static class PendingUpdateExtensions
{
    public static string PendingKey(this PendingUpdate u) => u.Key;
}
