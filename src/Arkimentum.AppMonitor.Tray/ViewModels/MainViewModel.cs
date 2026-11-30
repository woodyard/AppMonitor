using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Windows.Input;
using System.Windows.Threading;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Tray.Infrastructure;
using Arkimentum.AppMonitor.Tray.Resources;
using Arkimentum.AppMonitor.Tray.Services;
using Arkimentum.AppMonitor.UI;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Tray.ViewModels;

/// <summary>The main window: the status line, the progress banner and three tabs (updates, recent installs, details).</summary>
public sealed class MainViewModel : ObservableObject, IUpdateActions
{
    private const int MaxMonitoredAppsShown = 12;

    private readonly ILogger<MainViewModel> _log;
    private readonly AgentStateStore _store;
    private readonly IpcClientService _ipc;
    private readonly IWindowService _windows;
    private readonly ICloseAppsLauncher _closeApps;
    private readonly AppIconProvider _icons;
    private readonly RelayCommand _checkNowCommand;
    private readonly RelayCommand _updateAllCommand;
    private readonly DispatcherTimer _clock;

    public MainViewModel(ILogger<MainViewModel> log, AgentStateStore store, IpcClientService ipc, IWindowService windows,
        ICloseAppsLauncher closeApps, AgentUpdateViewModel agentUpdate, AppIconProvider icons)
    {
        _log = log;
        _store = store;
        _ipc = ipc;
        _windows = windows;
        _closeApps = closeApps;
        _icons = icons;
        AgentUpdate = agentUpdate;

        _checkNowCommand = new RelayCommand(CheckNow, () => _store.IsConnected && !_store.IsScanning);
        _updateAllCommand = new RelayCommand(UpdateAll,
            () => _store.IsConnected && !_store.UpdateAllPending && _store.InstallableUpdates.Count > 0);
        OpenLogFolderCommand = new RelayCommand(() => _windows.OpenLogFolder());
        AboutCommand = new RelayCommand(() => _windows.ShowAbout());

        _store.Changed += Refresh;

        // Relative times ("in 2 hours", "Deferred until …") stay honest without a message from the service.
        _clock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
        _clock.Tick += (_, _) => Refresh();
        _clock.Start();

        Refresh();
    }

    public ObservableCollection<UpdateViewModel> Updates { get; } = [];

    /// <summary>The agent's own update state and the two actions in the details footer; shared with the About dialog.</summary>
    public AgentUpdateViewModel AgentUpdate { get; }

    public ICommand CheckNowCommand => _checkNowCommand;

    /// <summary>Queues every update the user could start by hand; the button is only shown while there are some.</summary>
    public ICommand UpdateAllCommand => _updateAllCommand;

    public bool ShowUpdateAll => _store.IsConnected && _store.InstallableUpdates.Count > 0;

    public string UpdateAllText => Strings.UpdateAllCount(_store.InstallableUpdates.Count);

    public ICommand OpenLogFolderCommand { get; }

    public ICommand AboutCommand { get; }

    public string Title => Strings.MainWindowTitle;

    public string Subtitle => Strings.MainHeaderSubtitle;

    // ---------------------------------------------------------------- status

    public bool IsConnected => _store.IsConnected;

    public bool ShowDisconnectedBanner => !_store.IsConnected;

    public bool IsScanning => _store.IsScanning;

    public string StatusLine
    {
        get
        {
            if (!_store.IsConnected) return Strings.StatusDisconnected;
            // The banner already says "Checking for updates…"; repeating it here is noise. Only when an install owns
            // the banner does the header carry the check, so it stays visible somewhere.
            if (_store.IsScanning && !_bannerShowsCheck) return Strings.Checking;

            var parts = new List<string>(2);
            parts.Add(_store.LastScanUtc is { } last
                ? Strings.LastChecked(TimeFormat.Absolute(last))
                : Strings.NeverChecked);
            if (_store.NextScanUtc is { } next) parts.Add(Strings.NextCheck(TimeFormat.Absolute(next)));
            return string.Join(Strings.StatusSeparator, parts);
        }
    }

    // ---------------------------------------------------------------- progress banner

    /// <summary>The updates of the current round of installs and how each ended; the round ends when nothing is in progress.</summary>
    private readonly InstallRound _round = new();

    /// <summary>True while the progress banner is showing a check rather than an install; the header then stays quiet.</summary>
    private bool _bannerShowsCheck;

    /// <summary>True while the service is queueing, waiting for a close or installing something.</summary>
    public bool ShowProgressBanner { get; private set; }

    /// <summary>One line such as "Installing 7-Zip… (3 of 6 finished, 1 failed, 2 queued)".</summary>
    public string ProgressText { get; private set; } = string.Empty;

    /// <summary>
    /// Recomputes the progress line. "Finished" counts the updates of this round that installed (the service stops
    /// reporting them) or failed (they stay, in state Failed); see <see cref="InstallRound"/> for the rule.
    /// </summary>
    private void RefreshProgress()
    {
        _bannerShowsCheck = false;

        // The agent replacing itself owns the banner: the service stops and starts this tray, so nothing else can
        // be running at the same time (a request is refused while an application install is in flight).
        if (AgentUpdate.InProgress && AgentUpdate.IsEnabled)
        {
            _round.Reset();
            ShowProgressBanner = true;
            ProgressText = AgentUpdate.LatestVersion is { } version
                ? Strings.AgentUpdateProgress(version)
                : Strings.AgentUpdateProgressUnknown;
            return;
        }

        // Ends the round by itself when nothing is in progress.
        _round.Observe(_store.Updates);

        var inProgress = _store.UpdatesInProgress;
        // An installer downloaded ahead of its close prompt: the application still runs, and the user is asked once it is on disk.
        var prefetching = _store.Updates.FirstOrDefault(InstallProgressText.IsPrefetching);
        if (inProgress.Count == 0 && prefetching is not null && _store.IsConnected)
        {
            ShowProgressBanner = true;
            ProgressText = Strings.ProgressPrefetching(prefetching.DisplayName);
            return;
        }
        if (inProgress.Count == 0)
        {
            // A check shows the same banner as an install, so "Check now" visibly does something for the whole
            // minute a scan can take. Installs keep the banner when both run: they are what the user waits for.
            ShowProgressBanner = _store.IsConnected && _store.IsScanning;
            ProgressText = ShowProgressBanner ? Strings.ProgressChecking : string.Empty;
            _bannerShowsCheck = ShowProgressBanner;
            return;
        }

        var installing = _store.CurrentInstall;
        var head = installing is not null
            ? Strings.ProgressInstalling(installing.DisplayName)
            : prefetching is not null
                ? Strings.ProgressPrefetching(prefetching.DisplayName)
            : inProgress.Any(u => u.WaitingForInstallerSinceUtc is not null)
                ? Strings.ProgressWaitingForInstaller
                : inProgress.Any(u => u.State == UpdateState.WaitingForClose)
                    ? Strings.ProgressWaitingForClose
                    : Strings.ProgressPreparing;

        ShowProgressBanner = true;
        ProgressText = _round.ShowCounts
            ? $"{head} {Strings.ProgressCounts(_round.Finished, _round.Total, _round.Failed, _round.Queued)}"
            : head;
    }

    public bool ShowEmptyState => Updates.Count == 0;

    public string EmptySubtitle =>
        _store.LastScanUtc is { } last ? Strings.EmptySubtitle(TimeFormat.Absolute(last)) : Strings.EmptySubtitleNoScan;

    public string EmptyGlyph => Strings.EmptyGlyph;

    // ---------------------------------------------------------------- recent updates

    private string? _recentSignature;

    /// <summary>The latest finished installs (the service sends at most 10), one line each; replaced only when they change.</summary>
    public IReadOnlyList<RecentInstallViewModel> RecentInstalls { get; private set; } = [];

    public bool ShowRecentInstallsEmpty => RecentInstalls.Count == 0;

    // ---------------------------------------------------------------- sections (tabs under the header)

    /// <summary>The three views of the window; one shows at a time and gets the whole height.</summary>
    public enum WindowSection
    {
        Updates,
        Recent,
        Details,
    }

    private WindowSection _section = WindowSection.Updates;

    public bool IsUpdatesSelected { get => _section == WindowSection.Updates; set { if (value) Select(WindowSection.Updates); } }

    public bool IsRecentSelected { get => _section == WindowSection.Recent; set { if (value) Select(WindowSection.Recent); } }

    public bool IsDetailsSelected { get => _section == WindowSection.Details; set { if (value) Select(WindowSection.Details); } }

    /// <summary>"Updates", or "Updates · 2" when there are updates, so the count shows while another tab is open.</summary>
    public string UpdatesTabText => Updates.Count > 0 ? Strings.TabUpdatesCount(Updates.Count) : Strings.TabUpdates;

    /// <summary>Opens a section; the window resets to <see cref="WindowSection.Updates"/> each time it is shown.</summary>
    public void Select(WindowSection section)
    {
        if (_section == section) return;
        _section = section;
        OnPropertyChanged(nameof(IsUpdatesSelected), nameof(IsRecentSelected), nameof(IsDetailsSelected));
    }

    /// <summary>Rebuilds the rows when the history (or the date the times are relative to) changed; true when it did.</summary>
    private bool RefreshRecentInstalls()
    {
        var entries = _store.RecentInstalls;
        var signature = RecentInstallViewModel.Signature(entries);
        if (signature == _recentSignature) return false;
        _recentSignature = signature;
        // The tracked update of the same application lends a history row its icon path and process names.
        RecentInstalls = entries.Take(10)
            .Select(e => new RecentInstallViewModel(e,
                _store.Updates.FirstOrDefault(u => string.Equals(u.AppId, e.AppId, StringComparison.OrdinalIgnoreCase)), _icons))
            .ToList();
        return true;
    }

    // ---------------------------------------------------------------- details footer

    public string ScanIntervalText => _store.Settings.ScanIntervalMinutes > 0
        ? Strings.EveryDuration(TimeFormat.Duration(_store.Settings.ScanIntervalMinutes))
        : Strings.DetailsNone;

    public string NotificationIntervalText => _store.Settings.NotificationIntervalMinutes > 0
        ? Strings.EveryDuration(TimeFormat.Duration(_store.Settings.NotificationIntervalMinutes))
        : Strings.DetailsNone;

    /// <summary>
    /// The applications the service found on this device, and - when the configuration covers more than that - a line
    /// saying how much of it applies here. A service older than 1.2 sends the whole enabled set and no
    /// <c>ConfiguredAppCount</c>, which reads as "all of them apply" and shows exactly what it used to.
    /// </summary>
    public string MonitoredAppsText
    {
        get
        {
            var settings = _store.Settings;
            var apps = settings.MonitoredApps;
            var configured = settings.ConfiguredAppCount > 0 ? settings.ConfiguredAppCount : settings.MonitoredAppCount;

            if (apps.Count == 0)
                return configured > 0 ? Strings.MonitoredAppsNoneApply(configured) : Strings.DetailsNone;

            var shown = apps.Take(MaxMonitoredAppsShown).ToList();
            var text = new StringBuilder(string.Join(", ", shown));
            if (apps.Count > shown.Count) text.Append(", ").Append(Strings.AndMore(apps.Count - shown.Count));
            if (configured > apps.Count) text.Append('\n').Append(Strings.MonitoredAppsScope(apps.Count, configured));
            return text.ToString();
        }
    }

    public string SourcesText
    {
        get
        {
            var sources = new List<string>(2);
            if (_store.Settings.WingetEnabled) sources.Add(Strings.BadgeWinget);
            if (_store.Settings.WebSourcesEnabled) sources.Add(Strings.BadgeWeb);
            return sources.Count == 0 ? Strings.DetailsNone : string.Join(", ", sources);
        }
    }

    public string NotificationsText =>
        _store.Settings.NotificationsEnabled ? Strings.DetailsEnabled : Strings.DetailsDisabled;

    public string LogDirectory =>
        string.IsNullOrWhiteSpace(_store.Settings.LogDirectory) ? AppInfo.LogDirectory : _store.Settings.LogDirectory;

    public string ServiceVersion => string.IsNullOrWhiteSpace(_store.ServiceVersion) ? Strings.DetailsNone : _store.ServiceVersion!;

    /// <summary>
    /// Who manages this device: the organization's name once enrolled, "connecting" while the cloud connection is
    /// configured but the device has not enrolled yet, otherwise stand-alone. A 1.1.1 service sends none of the
    /// organization fields, which reads as stand-alone.
    /// </summary>
    public string OrganizationText
    {
        get
        {
            var settings = _store.Settings;
            if (!string.IsNullOrWhiteSpace(settings.OrganizationName)) return settings.OrganizationName!;
            if (settings.CloudConfigured) return Strings.OrganizationEnrolling;
            return Strings.OrganizationStandalone;
        }
    }

    // ---------------------------------------------------------------- lifetime

    /// <summary>Called when the window becomes visible: ask the service for a fresh snapshot.</summary>
    public void OnWindowShown()
    {
        _log.LogInformation("Main window shown");
        _ = _ipc.RequestStateAsync();
    }

    private async void CheckNow()
    {
        _log.LogInformation("User requested a scan");
        // Progress shows at once; the service only reports the scan once its worker loop has picked the request up.
        _store.MarkScanRequested();
        if (!await _ipc.RequestScanAsync().ConfigureAwait(true))
        {
            _log.LogWarning("The scan request was not sent: the service pipe is not connected");
            _store.CancelScanRequest();
        }
    }

    /// <summary>
    /// "Update all": one install request per installable update. Unlike a card's Update button it picks none of them,
    /// so the service keeps its own order (overdue first, then the shortest installs), and a card can still jump ahead.
    /// The service queues them and runs the installs one after another; the button greys out at once (the store
    /// remembers the requested keys) instead of staying live until the state message with "scheduled" comes back.
    /// </summary>
    private void UpdateAll()
    {
        var updates = _store.InstallableUpdates;
        if (updates.Count == 0) return;
        _log.LogInformation("User chose Update all: {Count} update(s): {Apps}", updates.Count,
            string.Join(", ", updates.Select(u => u.DisplayName)));
        var keys = updates.Select(u => u.Key).ToList();
        _store.BeginUpdateAll(keys);
        _ = _ipc.InstallAllAsync(keys);
    }

    /// <summary>Rebuilds the card list in place: cards are matched by <see cref="PendingUpdate.Key"/> so the UI stays stable.</summary>
    private void Refresh()
    {
        var connected = _store.IsConnected;
        var incoming = _store.Updates;
        var byKey = Updates.ToDictionary(vm => vm.Key, StringComparer.Ordinal);

        for (var index = 0; index < incoming.Count; index++)
        {
            var model = incoming[index];
            var local = _store.GetLocalStatus(model.Key);
            var localProgress = _store.GetLocalProgress(model.Key);
            if (byKey.TryGetValue(model.Key, out var existing))
            {
                existing.Update(model, connected, local, localProgress);
                var current = Updates.IndexOf(existing);
                if (current != index) Updates.Move(current, index);
            }
            else
            {
                Updates.Insert(index, new UpdateViewModel(model, this, connected, local, _icons, localProgress));
            }
        }

        for (var index = Updates.Count - 1; index >= incoming.Count; index--) Updates.RemoveAt(index);

        RefreshProgress();
        if (RefreshRecentInstalls()) OnPropertyChanged(nameof(RecentInstalls), nameof(ShowRecentInstallsEmpty));

        _checkNowCommand.RaiseCanExecuteChanged();
        _updateAllCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(
            nameof(ShowUpdateAll), nameof(UpdateAllText), nameof(ShowProgressBanner), nameof(ProgressText),
            nameof(IsConnected), nameof(ShowDisconnectedBanner), nameof(IsScanning), nameof(StatusLine),
            nameof(ShowEmptyState), nameof(UpdatesTabText), nameof(EmptySubtitle), nameof(ScanIntervalText), nameof(NotificationIntervalText),
            nameof(MonitoredAppsText), nameof(SourcesText), nameof(NotificationsText), nameof(LogDirectory),
            nameof(ServiceVersion), nameof(OrganizationText));
    }

    // ---------------------------------------------------------------- IUpdateActions

    public void Install(PendingUpdate update)
    {
        // The card's own button picks this update to go before the rest of the queue ("Update all" does not).
        _log.LogInformation("User chose Update for {App} ({Key}): it goes before the other queued updates", update.DisplayName, update.Key);
        _ = _ipc.InstallNowAsync(update.Key, prioritize: true);
    }

    public void Defer(PendingUpdate update, int minutes)
    {
        if (!update.CanDefer(DateTimeOffset.UtcNow))
        {
            _log.LogWarning("Ignoring a deferral for {Key}: it can no longer be deferred", update.Key);
            return;
        }
        _log.LogInformation("User deferred {App} by {Minutes} minutes", update.DisplayName, minutes);
        _ = _ipc.DeferAsync(update.Key, minutes);
    }

    public void Dismiss(PendingUpdate update)
    {
        _log.LogInformation("User chose Remind me later for {App}", update.DisplayName);
        _ = _ipc.DismissAsync(update.Key);
    }

    /// <summary>
    /// The card's "Close apps and update": the same answer as the prompt's own button, carried out at once by the
    /// coordinator (which logs it and works from the service's latest snapshot of the update) - no second question.
    /// </summary>
    public void CloseAppsAndUpdate(PendingUpdate update)
    {
        if (!_closeApps.CloseAndUpdate(update.Key))
            _log.LogInformation("Close apps and update for {App} had nothing to act on: the update moved on", update.DisplayName);
    }
}
