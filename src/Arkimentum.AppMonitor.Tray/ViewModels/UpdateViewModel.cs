using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Tray.Infrastructure;
using Arkimentum.AppMonitor.Tray.Resources;
using Arkimentum.AppMonitor.Tray.Services;
using Arkimentum.AppMonitor.UI;

namespace Arkimentum.AppMonitor.Tray.ViewModels;

/// <summary>How prominent an update's status line should be.</summary>
public enum StatusSeverity
{
    Normal,
    Attention,
    Error,
    Success,
}

/// <summary>What a card's buttons do. Implemented by <see cref="MainViewModel"/>.</summary>
public interface IUpdateActions
{
    void Install(PendingUpdate update);

    void Defer(PendingUpdate update, int minutes);

    void Dismiss(PendingUpdate update);

    /// <summary>
    /// "Close apps and update" on the card of an update that is waiting for the user: closes the blocking applications
    /// and asks the service to install, exactly as the close-apps prompt's own button does - whether the prompt is still
    /// on screen (it is taken down as answered) or went away (answered "Not now", closed, or unanswered for half a
    /// minute). The label says what it does, so it never shows the prompt to ask a second time.
    /// </summary>
    void CloseAppsAndUpdate(PendingUpdate update);
}

/// <summary>One update card.</summary>
public sealed class UpdateViewModel : ObservableObject
{
    /// <summary>The card's application icon, in logical pixels.</summary>
    public const int IconSize = 32;

    private readonly IUpdateActions _actions;
    private readonly AppIconProvider _icons;
    private readonly RelayCommand _installCommand;
    private readonly RelayCommand _dismissCommand;
    private readonly RelayCommand _closeAppsCommand;

    private PendingUpdate _update;
    private string? _localStatus;
    private LocalInstallProgress? _localProgress;
    private readonly InstallProgressClamp _clamp = new();
    private bool _isConnected;
    private string? _iconHints;
    private ImageSource? _icon;

    public UpdateViewModel(PendingUpdate update, IUpdateActions actions, bool isConnected, string? localStatus, AppIconProvider icons,
        LocalInstallProgress? localProgress = null)
    {
        _update = update;
        _localProgress = localProgress;
        _actions = actions;
        _icons = icons;
        _isConnected = isConnected;
        _localStatus = localStatus;

        _installCommand = new RelayCommand(() => _actions.Install(_update), () => IsInstallEnabled);
        _dismissCommand = new RelayCommand(() => _actions.Dismiss(_update), () => _isConnected);
        // Needs the service: after closing the applications the agent sends the install request, and closing someone's
        // apps for an install nobody hears about would be for nothing (the service re-prompts when the agent reconnects).
        _closeAppsCommand = new RelayCommand(() => _actions.CloseAppsAndUpdate(_update), () => _isConnected);
        DeferralOptions = [];
        RebuildDeferralOptions();
        RefreshProgress();
        RequestIcon();
    }

    public PendingUpdate Model => _update;

    public string Key => _update.Key;

    public ICommand InstallCommand => _installCommand;

    public ICommand DismissCommand => _dismissCommand;

    /// <summary>
    /// "Close apps and update": closes the blocking applications and asks the service to install, without asking the
    /// user again; offered only while the update is waiting for the user.
    /// </summary>
    public ICommand CloseAppsCommand => _closeAppsCommand;

    public ObservableCollection<DeferOptionViewModel> DeferralOptions { get; }

    // ---------------------------------------------------------------- identity

    public string DisplayName => string.IsNullOrWhiteSpace(_update.DisplayName) ? _update.AppId : _update.DisplayName;

    public string VersionText =>
        $"{(OwedReinstallText.IsMissing(_update) ? OwedReinstallText.NotInstalled : _update.InstalledVersion ?? Strings.UnknownVersion)}{Strings.VersionArrow}{_update.AvailableVersion ?? Strings.UnknownVersion}";

    public string SourceBadge => _update.Source == UpdateSource.Winget ? Strings.BadgeWinget : Strings.BadgeWeb;

    public string ContextBadge => _update.Context == InstallContext.User ? Strings.BadgeUser : Strings.BadgeSystem;

    /// <summary>The application's own icon once it has been found; until then, or when there is none, the view shows <see cref="Monogram"/>.</summary>
    public ImageSource? Icon
    {
        get => _icon;
        private set
        {
            if (SetProperty(ref _icon, value)) OnPropertyChanged(nameof(HasIcon));
        }
    }

    public bool HasIcon => _icon is not null;

    public string Monogram => AppIconLookup.Monogram(DisplayName);

    // ---------------------------------------------------------------- status

    public string StatusText
    {
        get
        {
            // What the install is doing ("Downloading · 312 of 825 MB"), from this agent's own reading of a user-context
            // install or from the service; an older service sends nothing and the card says "Installing…" as before.
            if (_progress.Status is { } progress) return progress;
            if (_localStatus is { Length: > 0 }) return _localStatus;
            // The update holds the install turn, but another installation (Windows Update, Intune) is using Windows
            // Installer; the service waits for it before it closes or starts anything.
            if (_update.WaitingForInstallerSinceUtc is not null && _update.State is not (UpdateState.Installing or UpdateState.Installed))
                return Strings.StateWaitingForInstaller;
            // Removed for its update and still to be installed again: that comes before any other reason.
            if (OwedReinstallText.Status(_update, DateTimeOffset.UtcNow) is { } missing) return missing;
            return _update.State switch
            {
                // The last attempt found Windows Installer busy; it is tried again by itself, so say when.
                UpdateState.Available when _update.InstallerBusyUntilUtc is { } retry && _update.IsHeldForInstaller(DateTimeOffset.UtcNow)
                    => Strings.StateInstallerBusyRetry(TimeFormat.Absolute(retry)),
                // The download server could not be reached; tried again by itself.
                UpdateState.Available when _update.NetworkRetryUtc is { } offline && _update.IsHeldForNetwork(DateTimeOffset.UtcNow)
                    => Strings.StateNetworkRetry(TimeFormat.Absolute(offline)),
                // The installer would not run beside processes that used its files; asked to close them, or tried again.
                UpdateState.Available when _update.InUseRetryUtc is { } inUse && _update.IsHeldForProcessesInUse(DateTimeOffset.UtcNow)
                    => Strings.StateProcessesInUseRetry(TimeFormat.Absolute(inUse)),
                // winget's package would only reinstall the installed version; the service checks it again at each turn.
                UpdateState.Available when _update.MislabeledInstallerVersion is { } carried
                    => Strings.StateMislabeled(_update.AvailableVersion ?? string.Empty, carried),
                // winget refuses the version for its installer type and the take-over is off: held until something changes.
                UpdateState.Available when _update.IsHeldAsTechnologyMismatch()
                    => Strings.StateTechnologyMismatch(_update.AvailableVersion ?? string.Empty),
                UpdateState.Available => Strings.StateAvailable,
                UpdateState.Deferred => Strings.StateDeferred(
                    _update.DeferredUntilUtc is { } until ? TimeFormat.Absolute(until) : Strings.DetailsNone),
                UpdateState.Scheduled => _update.PrioritizedUtc is not null ? Strings.StateScheduledFirst : Strings.StateScheduled,
                // The card is the only place left explaining this once the prompt's toast is gone (it goes away by
                // itself after half a minute), so it also says what its button does - at once, with no second question -
                // and, as the prompt did, which applications only the service can close.
                UpdateState.WaitingForClose => CloseAppsPrompt.CardWaitingText(_update, AppInfo.SessionId, ShowCloseApps),
                UpdateState.Installing => Strings.StateInstalling,
                UpdateState.Installed => Strings.StateInstalled(
                    _update.InstalledAtUtc is { } at ? TimeFormat.Absolute(at) : string.Empty).TrimEnd(),
                UpdateState.Failed => Strings.StateFailed(_update.LastError),
                _ => Strings.StateAvailable,
            };
        }
    }

    public StatusSeverity Severity => _update.State switch
    {
        UpdateState.Failed => StatusSeverity.Error,
        UpdateState.Installed => StatusSeverity.Success,
        UpdateState.WaitingForClose => StatusSeverity.Attention,
        not UpdateState.Installing when OwedReinstallText.IsMissing(_update) => StatusSeverity.Attention,
        _ => _update.IsPastDeadline(DateTimeOffset.UtcNow) ? StatusSeverity.Attention : StatusSeverity.Normal,
    };

    // ---------------------------------------------------------------- install progress

    private InstallProgressView _progress;

    /// <summary>The bar under the status line while the update installs; determinate only while a download visibly runs.</summary>
    public bool ShowInstallProgress => _update.State == UpdateState.Installing || _localProgress is not null || InstallProgressText.IsPrefetching(_update);

    public bool IsProgressIndeterminate => _progress.IsIndeterminate;

    public double ProgressValue => _progress.Value ?? 0;

    /// <summary>"Usually takes about 4 min" under a queued update, when this device has timed its earlier installs.</summary>
    public string QueuedHintText => InstallProgressText.QueuedHint(_update) ?? string.Empty;

    public bool HasQueuedHint => QueuedHintText.Length > 0;

    /// <summary>Recomputed on every refresh: the elapsed time moves with the window's 30-second clock.</summary>
    private void RefreshProgress()
    {
        var view = InstallProgressText.Format(_update, DateTimeOffset.UtcNow, _localProgress);
        if (view.Status is null && !ShowInstallProgress)
        {
            _clamp.Forget(Key);
            _progress = view;
            return;
        }
        _progress = _clamp.Apply(Key, _localProgress?.Phase ?? _update.InstallPhase,
            _localProgress?.DownloadTotalBytes ?? _update.DownloadTotalBytes, view);
    }

    public string DeadlineText =>
        _update.Mandatory && _update.DeadlineUtc is { } deadline ? Strings.RequiredBy(TimeFormat.Absolute(deadline)) : string.Empty;

    public bool HasDeadline => DeadlineText.Length > 0;

    // ---------------------------------------------------------------- buttons

    /// <summary>
    /// The pill at the top right of the card, as in an app store: "Update" installs this one before the rest of the
    /// queue, and on a card that is already queued ("Update all", policy) it reads "Update next" and moves it to the
    /// front. Not while it installs, once it was picked, or while it waits for the user to close applications (the
    /// card's "Close apps and update" is the way on then).
    /// </summary>
    public bool ShowInstall =>
        _localStatus is null
        && !InstallProgressText.IsPrefetching(_update)
        && _update.State is not (UpdateState.Installing or UpdateState.Installed or UpdateState.WaitingForClose)
        && !(_update.State == UpdateState.Scheduled && _update.PrioritizedUtc is not null);

    public string InstallText => _update.State == UpdateState.Scheduled ? Strings.UpdateAppNext
        : OwedReinstallText.IsMissing(_update) ? OwedReinstallText.Install : Strings.UpdateApp;

    public bool IsInstallEnabled => ShowInstall && _isConnected;

    /// <summary>
    /// "Close apps and update" on the card: only while the service is actually waiting for this update's blocking
    /// applications to close, and not while this agent is driving the install itself.
    /// </summary>
    public bool ShowCloseApps => _update.State == UpdateState.WaitingForClose && _localStatus is null;

    public bool ShowDefer => DeferralOptions.Count > 0;

    public bool ShowNoMoreDeferrals =>
        !ShowDefer &&
        _update.MaxDeferrals > 0 &&
        _update.DeferralCount >= _update.MaxDeferrals &&
        _update.State is not (UpdateState.Installing or UpdateState.Installed);

    public string DeferralsUsedText =>
        _update.MaxDeferrals > 0 ? Strings.DeferralsUsed(_update.DeferralCount, _update.MaxDeferrals) : string.Empty;

    public bool ShowRemindMeLater =>
        !_update.Mandatory &&
        _update.State is UpdateState.Available or UpdateState.Deferred or UpdateState.WaitingForClose or UpdateState.Failed &&
        _localStatus is null;

    /// <summary>The row of secondary actions under the card; the Update pill sits in the title row instead.</summary>
    public bool ShowAnyAction => ShowCloseApps || ShowDefer || ShowRemindMeLater || ShowNoMoreDeferrals;

    // ---------------------------------------------------------------- refresh

    public void Update(PendingUpdate update, bool isConnected, string? localStatus, LocalInstallProgress? localProgress = null)
    {
        _update = update;
        _localProgress = localProgress;
        _isConnected = isConnected;
        _localStatus = localStatus;
        RebuildDeferralOptions();
        RefreshProgress();
        RequestIcon();
        RaiseAll();
    }

    /// <summary>
    /// Asks for the icon when the card is new or the update now carries different hints (a fresh scan found an icon path).
    /// The provider caches per application, so the 30-second refresh never re-resolves anything.
    /// </summary>
    private void RequestIcon()
    {
        var request = AppIconRequest.For(_update);
        var hints = request.Hints;
        if (hints == _iconHints) return;
        _iconHints = hints;
        _icons.Deliver(request, IconSize, icon => { if (_iconHints == hints) Icon = icon; });
    }

    private void RebuildDeferralOptions()
    {
        var wanted = _update.CanDefer(DateTimeOffset.UtcNow) && _localStatus is null
            ? _update.DeferralOptionsMinutes.Where(m => m > 0).Distinct().ToList()
            : [];

        if (DeferralOptions.Select(o => o.Minutes).SequenceEqual(wanted)) return;
        DeferralOptions.Clear();
        foreach (var minutes in wanted)
            DeferralOptions.Add(new DeferOptionViewModel(minutes, m => _actions.Defer(_update, m)));
    }

    private void RaiseAll()
    {
        _installCommand.RaiseCanExecuteChanged();
        _dismissCommand.RaiseCanExecuteChanged();
        _closeAppsCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(
            nameof(DisplayName), nameof(Monogram), nameof(VersionText), nameof(SourceBadge), nameof(ContextBadge),
            nameof(StatusText), nameof(Severity), nameof(DeadlineText), nameof(HasDeadline),
            nameof(ShowInstall), nameof(InstallText), nameof(IsInstallEnabled), nameof(ShowCloseApps), nameof(ShowDefer),
            nameof(ShowNoMoreDeferrals), nameof(DeferralsUsedText), nameof(ShowRemindMeLater), nameof(ShowAnyAction),
            nameof(ShowInstallProgress), nameof(IsProgressIndeterminate), nameof(ProgressValue), nameof(QueuedHintText), nameof(HasQueuedHint));
    }
}
