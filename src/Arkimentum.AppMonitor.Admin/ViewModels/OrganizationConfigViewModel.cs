using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Windows.Input;
using Arkimentum.AppMonitor.Admin.Infrastructure;
using Arkimentum.AppMonitor.Admin.Resources;
using Arkimentum.AppMonitor.Admin.Services;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.UI;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Admin.ViewModels;

/// <summary>
/// One earlier version of the organization configuration, as the history list shows it.
///
/// <para>
/// The entry itself carries who, when, why and the version — not the document. Restoring fetches the revision from
/// <c>GET .../config/history/{historyId}</c> and loads it into the editor as a pending change; publishing it then
/// appends a new revision on top of the current one. The current version has nothing to restore.
/// </para>
/// </summary>
public sealed class ConfigHistoryRowViewModel
{
    public ConfigHistoryRowViewModel(ConfigHistoryEntry entry, bool isCurrent)
    {
        Entry = entry;
        ConfigVersion = entry.ConfigVersion;
        When = TimeFormat.Absolute(entry.UpdatedUtc);
        Relative = TimeFormat.Relative(entry.UpdatedUtc);
        By = Strings.OrganizationUpdatedBy(entry.UpdatedBy, Relative);
        Comment = string.IsNullOrWhiteSpace(entry.Comment) ? Strings.None : entry.Comment!;
        IsCurrent = isCurrent;
    }

    public ConfigHistoryEntry Entry { get; }
    public long HistoryId => Entry.Id;
    public string ConfigVersion { get; }
    public string When { get; }
    public string Relative { get; }
    public string By { get; }
    public string Comment { get; }
    public bool IsCurrent { get; }

    public bool CanRestore => !IsCurrent;
}

/// <summary>
/// The organization configuration document: one <see cref="ConfigurationEditor"/> over
/// <see cref="OrganizationConfigurationStore"/>, the Publish / Discard footer the two organization editor pages
/// share, and the version history.
///
/// <para>
/// Publishing is optimistic: the PUT carries the <c>configVersion</c> the editor started from, and a 409 means
/// somebody else published in the meantime. The administrator then chooses — reload their version, or re-GET and
/// publish these edits on top of it. Nothing is ever written silently over somebody else's work.
/// </para>
/// </summary>
public sealed class OrganizationConfigViewModel : ObservableObject
{
    private readonly ILogger<OrganizationConfigViewModel> _log;
    private readonly CloudSession _session;
    private readonly OrganizationConfigurationStore _store;
    private readonly IDialogService _dialogs;

    private readonly RelayCommand _publishCommand;
    private readonly RelayCommand _discardCommand;
    private readonly RelayCommand _reloadCommand;
    private readonly RelayCommand<ConfigHistoryRowViewModel> _restoreCommand;

    private bool _isBusy;
    private string? _restoredFrom;
    private string? _notice;
    private string? _error;
    private Guid? _loadedOrganization;

    public OrganizationConfigViewModel(
        ILogger<OrganizationConfigViewModel> log,
        ILogger<ConfigurationEditor> editorLog,
        CloudSession session,
        OrganizationConfigurationStore store,
        CatalogService catalog,
        IDialogService dialogs)
    {
        _log = log;
        _session = session;
        _store = store;
        _dialogs = dialogs;

        // No detection tester: "Test detection" checks this machine, which says nothing about a fleet.
        Editor = new ConfigurationEditor(editorLog, store, catalog, tester: null);

        _publishCommand = new RelayCommand(Publish, () => !_isBusy && HasDocument && Editor.CanApply);
        _discardCommand = new RelayCommand(Discard, () => !_isBusy && Editor.IsDirty);
        _reloadCommand = new RelayCommand(ReloadPressed, () => !_isBusy && _session.OrganizationId is not null);
        _restoreCommand = new RelayCommand<ConfigHistoryRowViewModel>(Restore, row => row is { CanRestore: true } && !_isBusy && HasDocument);

        Editor.Changed += OnEditorChanged;
        _session.Changed += OnSessionChanged;
    }

    public ConfigurationEditor Editor { get; }

    public ObservableCollection<ConfigHistoryRowViewModel> History { get; } = [];

    public bool HasHistory => History.Count > 0;

    /// <summary>How many versions the organization has in total, not how many are listed.</summary>
    public int HistoryTotal { get; private set; }

    public string HistoryCountText => Strings.VersionHistoryCount(History.Count, HistoryTotal);

    public bool HasDocument => _store.HasDocument;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value)) RaiseCanExecuteChanged();
        }
    }

    public string? Notice
    {
        get => _notice;
        private set
        {
            if (SetProperty(ref _notice, value)) OnPropertyChanged(nameof(HasNotice));
        }
    }

    public bool HasNotice => !string.IsNullOrEmpty(_notice);

    public string? Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value)) OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_error);

    public string VersionText => _store.ConfigVersion is { } v ? Strings.OrganizationConfigVersion(v) : Strings.OrganizationNotLoaded;

    public string UpdatedText => _store.UpdatedUtc is null
        ? Strings.None
        : Strings.OrganizationUpdatedBy(_store.UpdatedBy, TimeFormat.Absolute(_store.UpdatedUtc));

    public ICommand PublishCommand => _publishCommand;

    public ICommand DiscardCommand => _discardCommand;

    public ICommand ReloadCommand => _reloadCommand;

    public ICommand RestoreCommand => _restoreCommand;

    // ---------------------------------------------------------------- load

    /// <summary>Loads the document (and its history) when the selected organization has changed.</summary>
    public void EnsureLoaded() => _ = EnsureLoadedAsync();

    /// <summary>
    /// The same as <see cref="EnsureLoaded"/>, but returns the load in flight. A page that is about to put something
    /// into the editor (the Inventory page adding applications) must wait for it: a reload rebuilds every row from the
    /// server document, so an addition made before the first load completed was silently discarded when the
    /// Applications page was opened next. Completed when nothing needs loading.
    /// </summary>
    public Task EnsureLoadedAsync()
    {
        if (_session.OrganizationId is not { } id) return Task.CompletedTask;
        if (_loadTask is { IsCompleted: false } running) return running;
        if (_loadedOrganization == id && HasDocument) return Task.CompletedTask;
        return ReloadAsync();
    }

    private Task? _loadTask;

    /// <summary>The Reload button. Only the button asks: the other loads have no edits to lose, or have asked already.</summary>
    private void ReloadPressed()
    {
        if (Editor.IsDirty &&
            !_dialogs.Confirm(Strings.ConfirmDiscardTitle, Strings.ConfirmReloadOrganizationBody, Strings.Discard, Strings.KeepEditing)) return;
        _ = ReloadAsync();
    }

    /// <summary>One load at a time; a second request while one is running joins it instead of starting another.</summary>
    private Task ReloadAsync()
    {
        if (_loadTask is { IsCompleted: false } running) return running;
        return _loadTask = ReloadCoreAsync();
    }

    /// <summary>
    /// Loads the selected organization's document. A load can outlast a switch to another organization (requests made
    /// meanwhile join this task instead of starting their own), so an answer for an organization that is no longer
    /// selected is dropped and the load starts over for the one that is.
    /// </summary>
    private async Task ReloadCoreAsync()
    {
        IsBusy = true;
        Error = null;
        Notice = null;
        try
        {
            while (_session.OrganizationId is { } id)
            {
                try
                {
                    var config = await _session.GetConfigAsync(id, CancellationToken.None).ConfigureAwait(true);
                    if (_session.OrganizationId == id)
                    {
                        _store.Accept(config.Settings, config.ConfigVersion, config.UpdatedUtc, config.UpdatedBy);
                        Editor.Reload();
                        _loadedOrganization = id;
                        _log.LogInformation("Loaded organization configuration {Version} ({Global} global value(s), {Apps} application(s)).",
                            config.ConfigVersion, config.Settings.Global.Count, config.Settings.Apps.Count);
                        await LoadHistoryAsync(id).ConfigureAwait(true);
                    }
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Loading the organization configuration failed.");
                    if (_session.OrganizationId == id) Error = CloudSession.Describe(ex);
                }
                if (_session.OrganizationId == id) break;
                _log.LogInformation("Another organization was selected while the configuration of {Id} loaded; starting over.", id);
            }
        }
        finally
        {
            IsBusy = false;
            RefreshHeader();
        }
    }

    /// <summary>The newest page of history entries; the list is informational, so one page is enough.</summary>
    private const int HistoryPageSize = 20;

    private async Task LoadHistoryAsync(Guid organization)
    {
        History.Clear();
        try
        {
            var page = await _session.GetConfigHistoryAsync(organization, 1, HistoryPageSize, CancellationToken.None).ConfigureAwait(true);
            if (_loadedOrganization != organization) return;
            foreach (var entry in page.Items.OrderByDescending(e => e.UpdatedUtc))
                History.Add(new ConfigHistoryRowViewModel(entry, entry.ConfigVersion == _store.ConfigVersion));
            HistoryTotal = page.Total;
        }
        catch (Exception ex)
        {
            // A missing history is not a reason to refuse to edit; the editor is already usable.
            _log.LogWarning(ex, "Loading the organization configuration history failed.");
        }
        OnPropertyChanged(nameof(HasHistory), nameof(HistoryTotal), nameof(HistoryCountText));
    }

    // ---------------------------------------------------------------- publish

    private async void Publish()
    {
        if (_loadedOrganization is not { } organization) return;
        var comment = new TextInputViewModel(Strings.PublishCommentTitle, Strings.PublishCommentPrompt,
            string.Empty, Strings.ButtonPublish, _ => null);
        if (!_dialogs.ShowDialog(comment)) return;
        await PublishAsync(organization, comment.Text.Trim(), _store.ConfigVersion).ConfigureAwait(true);
    }

    /// <summary>
    /// Publishes the editor's document to <paramref name="organization"/>, the one it was loaded from. When another
    /// organization has been selected meanwhile the editor no longer holds that document, and nothing is written.
    /// </summary>
    private async Task PublishAsync(Guid organization, string? comment, string? baseVersion)
    {
        if (!StillEditing(organization)) return;
        IsBusy = true;
        Error = null;
        Notice = null;
        var document = Editor.ToDocument();
        try
        {
            _log.LogInformation("Publishing the organization configuration ({Global} global value(s), {Apps} application(s)) over base version {Base}.",
                document.Global.Count, document.Apps.Count, baseVersion ?? "(none)");
            var response = await _session.PutConfigAsync(organization, document, baseVersion, string.IsNullOrWhiteSpace(comment) ? null : comment,
                CancellationToken.None).ConfigureAwait(true);
            _log.LogInformation("Published the organization configuration as version {Version}.", response.ConfigVersion);
            await AcceptPublishedAsync(organization, response, Strings.PublishedNotice).ConfigureAwait(true);
        }
        catch (CloudException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            _log.LogInformation("The organization configuration was published by somebody else; asking what to do.");
            IsBusy = false;
            await ResolveConflictAsync(organization, comment, document).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Publishing the organization configuration failed.");
            if (_loadedOrganization == organization) Error = CloudSession.Describe(ex);
        }
        finally
        {
            IsBusy = false;
            RefreshHeader();
        }
    }

    /// <summary>True while the editor holds this organization's document and it is still the selected one.</summary>
    private bool StillEditing(Guid organization)
    {
        if (_loadedOrganization == organization && _session.OrganizationId == organization) return true;
        _log.LogWarning("Nothing was published: organization {Id} is no longer the one being edited.", organization);
        return false;
    }

    /// <summary>The published document becomes the baseline, unless the editor has moved on to another organization.</summary>
    private async Task AcceptPublishedAsync(Guid organization, OrganizationConfigResponse response, string notice)
    {
        if (_loadedOrganization != organization) return;
        _store.Accept(response.Settings, response.ConfigVersion, response.UpdatedUtc, response.UpdatedBy);
        Editor.Reload();
        RestoredFrom = null;
        Notice = notice;
        await LoadHistoryAsync(organization).ConfigureAwait(true);
    }

    /// <summary>
    /// 409: publish ours on top of theirs (Overwrite = re-GET, then PUT), take theirs (Reload), or - also what Esc and
    /// the X mean - neither: the edits stay, on the version they started from, so the next publish asks again.
    /// </summary>
    private async Task ResolveConflictAsync(Guid organization, string? comment, Configuration.SettingsDocument pending)
    {
        if (_loadedOrganization != organization) return;
        // Discarded while the publish was on its way (the administrator left the page): there is nothing left to choose.
        var choice = Editor.IsDirty
            ? _dialogs.Choose(Strings.ConflictTitle, Strings.ConflictBody, Strings.ConflictOverwrite, Strings.ConflictReload, Strings.KeepEditing)
            : DialogChoice.Alternative;
        if (choice == DialogChoice.Alternative)
        {
            await ReloadAsync().ConfigureAwait(true);
            return;
        }
        if (choice != DialogChoice.Accept)
        {
            _log.LogInformation("Kept the pending edits over version {Base}; nothing was published.", _store.ConfigVersion ?? "(none)");
            Notice = Strings.ConflictKeptNotice;
            return;
        }
        if (!StillEditing(organization)) return;

        IsBusy = true;
        try
        {
            var current = await _session.GetConfigAsync(organization, CancellationToken.None).ConfigureAwait(true);
            _log.LogInformation("Overwriting organization configuration version {Version} with the pending edits.", current.ConfigVersion);
            var response = await _session.PutConfigAsync(organization, pending, current.ConfigVersion,
                string.IsNullOrWhiteSpace(comment) ? null : comment, CancellationToken.None).ConfigureAwait(true);
            await AcceptPublishedAsync(organization, response, Strings.OverwroteNotice).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Overwriting the organization configuration failed.");
            if (_loadedOrganization == organization) Error = CloudSession.Describe(ex);
        }
    }

    // ---------------------------------------------------------------- discard / restore

    private void Discard()
    {
        if (ConfirmDiscard()) DiscardEdits();
    }

    private void DiscardEdits()
    {
        Editor.Discard();
        RestoredFrom = null;
        Notice = null;
        Error = null;
    }

    /// <summary>
    /// Loads one historical revision into the editor as a pending change. Nothing is written here: the
    /// administrator reviews the restored document and publishes it, and that publish carries the <em>current</em>
    /// version as its base — so a restore appends a new revision instead of rewinding the history.
    /// </summary>
    private async void Restore(ConfigHistoryRowViewModel? row)
    {
        if (row is not { CanRestore: true } || _loadedOrganization is not { } organization) return;
        if (Editor.IsDirty && !ConfirmDiscard()) return;

        IsBusy = true;
        Error = null;
        Notice = null;
        try
        {
            var revision = await _session.GetConfigRevisionAsync(organization, row.HistoryId, CancellationToken.None).ConfigureAwait(true);
            if (_loadedOrganization != organization) return;
            Editor.LoadPending(revision.Settings);
            RestoredFrom = revision.ConfigVersion;
            Notice = Strings.RestoredNotice(revision.ConfigVersion);
            _log.LogInformation(
                "Loaded organization configuration revision {HistoryId} ({Version}, {Global} global value(s), {Apps} application(s)) into the editor; publishing it will append a new revision over {Current}.",
                row.HistoryId, revision.ConfigVersion, revision.Settings.Global.Count, revision.Settings.Apps.Count,
                _store.ConfigVersion ?? "(none)");
        }
        catch (Exception ex)
        {
            if (_loadedOrganization == organization) Error = CloudSession.Describe(ex);
            _log.LogWarning(ex, "Loading configuration revision {HistoryId} failed.", row.HistoryId);
        }
        finally
        {
            IsBusy = false;
            RefreshHeader();
        }
    }

    /// <summary>The version the pending document was restored from, or null when it was not restored.</summary>
    public string? RestoredFrom
    {
        get => _restoredFrom;
        private set
        {
            if (SetProperty(ref _restoredFrom, value)) OnPropertyChanged(nameof(IsRestored), nameof(RestoredBadge));
        }
    }

    public bool IsRestored => !string.IsNullOrEmpty(_restoredFrom) && Editor.IsDirty;

    public string RestoredBadge => Strings.RestoredFromVersion(_restoredFrom ?? string.Empty);

    /// <summary>
    /// Called by the shell before it leaves an organization editor page, signs out or closes, and by the Connect page before
    /// it leaves the organization. A confirmed leave really discards the edits: left in the editor they would go out with a
    /// later publish. False keeps the page open. <paramref name="body"/> says what discards them, when that is not leaving
    /// the page.
    /// </summary>
    public bool ConfirmLeave(string? body = null)
    {
        if (!Editor.IsDirty) return true;
        if (!ConfirmDiscard(body)) return false;
        DiscardEdits();
        return true;
    }

    private bool ConfirmDiscard(string? body = null) =>
        _dialogs.Confirm(Strings.ConfirmDiscardTitle, body ?? Strings.ConfirmDiscardOrganizationBody, Strings.Discard, Strings.KeepEditing);

    // ---------------------------------------------------------------- change tracking

    private void OnSessionChanged()
    {
        if (_session.OrganizationId == _loadedOrganization) return;
        _store.Clear();
        _loadedOrganization = null;
        History.Clear();
        Editor.Reload();
        Notice = null;
        Error = null;
        RefreshHeader();
        OnPropertyChanged(nameof(HasHistory), nameof(HistoryTotal), nameof(HistoryCountText));
    }

    private void OnEditorChanged()
    {
        // A restore is itself an unsaved change, so its notice survives; any further edit clears it.
        if (Editor.IsDirty && _restoredFrom is null) Notice = null;
        if (!Editor.IsDirty) RestoredFrom = null;
        OnPropertyChanged(nameof(IsRestored));
        RaiseCanExecuteChanged();
    }

    private void RefreshHeader()
    {
        OnPropertyChanged(nameof(HasDocument), nameof(VersionText), nameof(UpdatedText));
        RaiseCanExecuteChanged();
    }

    private void RaiseCanExecuteChanged()
    {
        _publishCommand.RaiseCanExecuteChanged();
        _discardCommand.RaiseCanExecuteChanged();
        _reloadCommand.RaiseCanExecuteChanged();
        _restoreCommand.RaiseCanExecuteChanged();
    }
}
