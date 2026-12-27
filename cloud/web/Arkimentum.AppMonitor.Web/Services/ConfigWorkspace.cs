using Arkimentum.AppMonitor.Api.Contracts;
using Arkimentum.AppMonitor.Web.Editing;

namespace Arkimentum.AppMonitor.Web.Services;

/// <summary>
/// The one pending organization configuration the Applications page, the Settings page and the Inventory page all
/// edit, plus the publish/discard/history machinery around it.
///
/// <para>
/// Publishing is optimistic: the PUT carries the version the editor started from as <c>If-Match</c>, and a 409 means
/// somebody else published in the meantime. The administrator then chooses - reload theirs, or re-GET and publish
/// these edits on top of it. Nothing is ever written silently over somebody else's work.
/// </para>
///
/// <para>
/// A document belongs to the organization it was read from. Switching organizations starts a new epoch, and every
/// answer that arrives for an earlier one is dropped, so one organization's document can neither be shown nor
/// published as another's.
/// </para>
///
/// <para>
/// Signing in again leaves the page. <see cref="PrepareForSignInAsync"/> stores the pending changes first, and the load
/// after the sign-in brings them back.
/// </para>
///
/// <para>Ported from <c>src/Arkimentum.AppMonitor.Admin/ViewModels/OrganizationConfigViewModel.cs</c>.</para>
/// </summary>
public sealed class ConfigWorkspace
{
    /// <summary>The history list is informational; one page of it is enough.</summary>
    private const int HistoryPageSize = 20;

    private readonly AdminApiClient _api;
    private readonly OrganizationState _organizations;
    private readonly CatalogService _catalog;
    private readonly DraftStore _drafts;

    /// <summary>The organization this workspace works on: the one being loaded, or the one that is loaded.</summary>
    private Guid? _organization;
    /// <summary>The organization the document in the editor was read from; the only one it is published to.</summary>
    private Guid? _loadedOrganization;
    private int _epoch;
    private Task? _loading;
    /// <summary>What was stored for signing in again and is still in this workspace as well.</summary>
    private (Guid Organization, string Account)? _stored;
    /// <summary>The server's document when the changes that were brought back belong to an earlier one.</summary>
    private ConfigFetch? _newer;

    public ConfigWorkspace(AdminApiClient api, OrganizationState organizations, CatalogService catalog, DraftStore drafts)
    {
        _api = api;
        _organizations = organizations;
        _catalog = catalog;
        _drafts = drafts;
        Editor = new ConfigDocumentEditor(_catalog.Find);
        Editor.Changed += () => Changed?.Invoke();
        _organizations.Changed += OnOrganizationChanged;
    }

    /// <summary>Raised whenever anything the pages show has changed.</summary>
    public event Action? Changed;

    public ConfigDocumentEditor Editor { get; }

    public bool HasDocument { get; private set; }

    public bool IsBusy { get; private set; }

    public string? ConfigVersion { get; private set; }

    public DateTimeOffset? UpdatedUtc { get; private set; }

    public string? UpdatedBy { get; private set; }

    public string? Error { get; private set; }

    public string? Notice { get; private set; }

    /// <summary>The heading over <see cref="Notice"/>; most of them report a publish.</summary>
    public string NoticeTitle => _broughtBack ? "Changes kept" : "Published";

    private bool _broughtBack;

    /// <summary>The version the pending document was restored from, or null when it was not restored.</summary>
    public string? RestoredFrom { get; private set; }

    public IReadOnlyList<ConfigHistoryEntry> History { get; private set; } = [];

    public int HistoryTotal { get; private set; }

    /// <summary>Set while a 409 is waiting to be answered; the page shows "reload theirs" / "overwrite".</summary>
    public bool HasConflict { get; private set; }

    public bool IsDirty => Editor.IsDirty;

    /// <summary>The page is being left to sign in again, with the pending changes stored: no reason to hold it back.</summary>
    public bool IsLeavingForSignIn { get; private set; }

    /// <summary>Leaving the page would lose something.</summary>
    public bool HoldsUnstoredChanges => IsDirty && !IsLeavingForSignIn;

    public bool CanPublish => Editor.CanPublish && HasDocument && !IsBusy;

    /// <summary>"Publish mine over it" sends what the editor holds now, so that has to be publishable.</summary>
    public bool CanPublishOver => HasConflict && HasDocument && !IsBusy && !Editor.HasProblems;

    public bool ShowAdvanced { get; set; }

    // ---------------------------------------------------------------- load

    /// <summary>
    /// Loads the document and its history when the selected organization changed. A page that is about to put
    /// something into the editor (Inventory adding applications) must await this: a load rebuilds every row from the
    /// server document, so an addition made before the first load completed would be silently discarded.
    /// </summary>
    public Task EnsureLoadedAsync()
    {
        if (_organizations.OrganizationId is not { } id) return Task.CompletedTask;
        if (_organization == id && _loadedOrganization == id && HasDocument && _loading is not { IsCompleted: false }) return Task.CompletedTask;
        return ReloadAsync();
    }

    /// <summary>
    /// Re-reads the document from the server, throwing away any pending edits. Joins a load of the same organization
    /// that is already running, and does nothing while that organization's document is being published.
    /// </summary>
    public Task ReloadAsync()
    {
        if (_organizations.OrganizationId is not { } id) return Task.CompletedTask;
        SwitchTo(id);
        if (_loading is { IsCompleted: false } running) return running;
        if (IsBusy) return Task.CompletedTask;
        return _loading = ReloadCoreAsync(id);
    }

    private async Task ReloadCoreAsync(Guid id)
    {
        var epoch = Begin();
        try
        {
            await _catalog.EnsureLoadedAsync().ConfigureAwait(false);
            if (IsStale(id, epoch)) return;
            var fetch = await _api.GetConfigAsync(id).ConfigureAwait(false);
            if (IsStale(id, epoch)) return;
            // Only what an earlier visit to the page stored: a reload in this one gives the changes up.
            var account = _organizations.Account ?? string.Empty;
            var draft = _stored is null ? await _drafts.ReadAsync(id, account).ConfigureAwait(false) : null;
            if (IsStale(id, epoch)) return;
            Accept(id, fetch);
            Editor.Load(fetch.Config.Settings);
            RestoredFrom = null;
            HasConflict = false;
            if (draft is { } kept)
            {
                BringBack(kept.Draft, kept.Document, fetch);
                await _drafts.RemoveAsync(id, account).ConfigureAwait(false);
            }
            else
            {
                await ForgetStoredAsync().ConfigureAwait(false);
            }
            await LoadHistoryAsync(id, epoch).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!IsStale(id, epoch)) Error = ApiException.Describe(ex);
        }
        finally
        {
            End(epoch);
        }
    }

    /// <summary>
    /// Puts the changes stored before signing in again back into the editor. When somebody published meanwhile this is the
    /// same conflict as a publish that comes too late, with the same two answers; the workspace keeps saying which version
    /// the changes were made on, so an ordinary Publish is refused as well.
    /// </summary>
    private void BringBack(PendingDraft draft, SettingsDocument document, ConfigFetch fetch)
    {
        Editor.LoadPending(document);
        if (!Editor.IsDirty) return;   // that is what is published by now
        RestoredFrom = draft.RestoredFrom;
        if (draft.BaseVersion == ConfigVersion)
        {
            Notice = "Your unpublished changes from before you signed in again are back. They still have to be published.";
            _broughtBack = true;
            return;
        }
        _newer = fetch;
        ConfigVersion = draft.BaseVersion;
        UpdatedUtc = draft.UpdatedUtc;
        UpdatedBy = draft.UpdatedBy;
        HasConflict = true;
        Error = "Your unpublished changes are back, but a newer version was published before you had signed in again.";
    }

    private async Task LoadHistoryAsync(Guid organizationId, int epoch)
    {
        List<ConfigHistoryEntry> entries = [];
        var total = 0;
        try
        {
            var page = await _api.GetConfigHistoryAsync(organizationId, 1, HistoryPageSize).ConfigureAwait(false);
            entries = [.. page.Items.OrderByDescending(e => e.UpdatedUtc)];
            total = page.Total;
        }
        catch
        {
            // A missing history is no reason to refuse to edit; the editor is already usable.
        }
        if (IsStale(organizationId, epoch)) return;
        History = entries;
        HistoryTotal = total;
    }

    // ---------------------------------------------------------------- publish

    /// <summary>
    /// Publishes the pending document over the version it was loaded from. A 409 leaves the edits in place and puts
    /// the workspace into <see cref="HasConflict"/>, which the footer answers with Reload or Overwrite.
    /// </summary>
    public Task PublishAsync(string? comment) => PutAsync(comment, overNewer: false);

    /// <summary>409, "take theirs": throw the pending edits away and re-read the server's document.</summary>
    public async Task ResolveWithTheirsAsync()
    {
        if (IsBusy || _organizations.OrganizationId is not { } id) return;
        SwitchTo(id);
        var epoch = _epoch;
        await ReloadAsync().ConfigureAwait(false);
        if (IsStale(id, epoch) || Error is not null) return;
        Notice = "Reloaded the newer version; your edits were discarded.";
        Changed?.Invoke();
    }

    /// <summary>
    /// 409, "publish mine on top": re-GET for the current version, then PUT what the editor holds now over it -
    /// including anything changed since the conflict was reported.
    /// </summary>
    public Task ResolveWithMineAsync(string? comment) => HasConflict ? PutAsync(comment, overNewer: true) : Task.CompletedTask;

    private async Task PutAsync(string? comment, bool overNewer)
    {
        // Only to the organization the document came from, whatever the switcher says meanwhile.
        if (IsBusy || !HasDocument || Editor.HasProblems || _loadedOrganization is not { } id || _organizations.OrganizationId != id) return;
        var epoch = Begin();
        try
        {
            var baseVersion = ConfigVersion;
            if (overNewer)
            {
                baseVersion = (await _api.GetConfigAsync(id).ConfigureAwait(false)).BaseVersion;
                if (IsStale(id, epoch)) return;
            }
            var sent = Editor.ToDocument();
            var sentJson = sent.ToJson();
            var fetch = await _api.PutConfigAsync(id, sent, baseVersion, comment).ConfigureAwait(false);
            if (IsStale(id, epoch)) return;

            Accept(id, fetch);
            // The pages are disabled while this runs, but an edit that still got in stays pending instead of vanishing.
            var current = Editor.ToDocument();
            Editor.Load(fetch.Config.Settings);
            if (!string.Equals(current.ToJson(), sentJson, StringComparison.Ordinal)) Editor.LoadPending(current);
            RestoredFrom = null;
            HasConflict = false;
            await ForgetStoredAsync().ConfigureAwait(false);
            if (IsStale(id, epoch)) return;
            Notice = overNewer
                ? "Published over the newer version."
                : "Published. Devices pick the new configuration up on their next sync.";
            await LoadHistoryAsync(id, epoch).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.IsConflict)
        {
            if (IsStale(id, epoch)) return;
            HasConflict = true;
            Error = "Somebody else published a newer version while you were editing.";
        }
        catch (Exception ex)
        {
            if (IsStale(id, epoch)) return;
            HasConflict = false;
            Error = ApiException.Describe(ex);
        }
        finally
        {
            End(epoch);
        }
    }

    public void Discard()
    {
        // The editor goes back to the newer document, so it is that version the next change is made on.
        if (_newer is { } newer && _loadedOrganization is { } id) Accept(id, newer);
        _ = ForgetStoredAsync();
        Editor.Discard();
        RestoredFrom = null;
        HasConflict = false;
        Notice = null;
        Error = null;
        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- signing in again

    /// <summary>
    /// Stores the pending changes, and which organization this tab shows, before the page is left to sign in again. False
    /// when there are changes and the browser would not store them: leaving would lose them, so the administrator decides.
    /// </summary>
    public async Task<bool> PrepareForSignInAsync()
    {
        await _organizations.KeepSelectionForSignInAsync().ConfigureAwait(false);
        if (IsDirty)
        {
            if (_loadedOrganization is not { } id || _organizations.Account is not { } account) return false;
            var draft = new PendingDraft(ConfigVersion, UpdatedUtc, UpdatedBy, RestoredFrom, Editor.ToDocument().ToJson());
            if (!await _drafts.SaveAsync(id, account, draft).ConfigureAwait(false)) return false;
            _stored = (id, account);
        }
        IsLeavingForSignIn = true;
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Loads the document when changes to it are waiting from before signing in again. The page that is on screen may not
    /// need the document itself, and the changes must not look lost until one is opened that does.
    /// </summary>
    public async Task LoadStoredChangesAsync()
    {
        if (HasDocument || _organizations.OrganizationId is not { } id || _organizations.Account is not { } account) return;
        if (await _drafts.ReadAsync(id, account).ConfigureAwait(false) is not null) await EnsureLoadedAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The console is on screen again without the page having been reloaded, so the sign-in did not happen. The changes
    /// are still here, and the stored copy would only grow old.
    /// </summary>
    public Task ReturnedFromSignInAsync()
    {
        IsLeavingForSignIn = false;
        return ForgetStoredAsync();
    }

    private Task ForgetStoredAsync()
    {
        if (_stored is not { } stored) return Task.CompletedTask;
        _stored = null;
        return _drafts.RemoveAsync(stored.Organization, stored.Account);
    }

    // ---------------------------------------------------------------- history

    /// <summary>
    /// Loads one historical revision into the editor as a pending change. Nothing is written here: the administrator
    /// reviews the restored document and publishes it, and that publish carries the <em>current</em> version as its
    /// base - so a restore appends a new revision instead of rewinding the history.
    /// <para>
    /// It takes the place of everything in the editor. Returns false, with nothing changed, when that would throw
    /// unpublished changes away and the administrator has not agreed to it (<paramref name="discardChanges"/>).
    /// </para>
    /// </summary>
    public async Task<bool> RestoreAsync(long historyId, bool discardChanges = false)
    {
        if (IsDirty && !discardChanges) return false;
        if (IsBusy || !HasDocument || _loadedOrganization is not { } id || _organizations.OrganizationId != id) return true;
        var epoch = Begin();
        try
        {
            var revision = await _api.GetConfigRevisionAsync(id, historyId).ConfigureAwait(false);
            if (IsStale(id, epoch)) return true;
            if (IsDirty && !discardChanges) return false;   // an edit that got in meanwhile
            Editor.LoadPending(revision.Settings);
            RestoredFrom = revision.ConfigVersion;
            Notice = $"Loaded version {revision.ConfigVersion} into the editor. Publish it to make it the current version.";
        }
        catch (Exception ex)
        {
            if (!IsStale(id, epoch)) Error = ApiException.Describe(ex);
        }
        finally
        {
            End(epoch);
        }
        return true;
    }

    /// <summary>The settings of one revision, for the "view" pane of the history drawer.</summary>
    public async Task<OrganizationConfigResponse?> ViewAsync(long historyId)
    {
        if (_loadedOrganization is not { } id) return null;
        var epoch = _epoch;
        try
        {
            var revision = await _api.GetConfigRevisionAsync(id, historyId).ConfigureAwait(false);
            return IsStale(id, epoch) ? null : revision;
        }
        catch (Exception ex)
        {
            if (IsStale(id, epoch)) return null;
            Error = ApiException.Describe(ex);
            Changed?.Invoke();
            return null;
        }
    }

    public bool IsCurrent(ConfigHistoryEntry entry) => entry.ConfigVersion == ConfigVersion;

    // ---------------------------------------------------------------- plumbing

    public void ClearNotice()
    {
        Notice = null;
        Changed?.Invoke();
    }

    public void ClearError()
    {
        Error = null;
        Changed?.Invoke();
    }

    /// <summary>True when the organization was switched since the operation began: its answer is somebody else's now.</summary>
    private bool IsStale(Guid organizationId, int epoch) => epoch != _epoch || _organizations.OrganizationId != organizationId;

    private void Accept(Guid organizationId, ConfigFetch fetch)
    {
        _loadedOrganization = organizationId;
        _newer = null;
        // The ETag is the version to send back as If-Match; the body repeats it for clients that cannot read headers.
        ConfigVersion = fetch.BaseVersion;
        UpdatedUtc = fetch.Config.UpdatedUtc;
        UpdatedBy = fetch.Config.UpdatedBy;
        HasDocument = true;
    }

    /// <summary>Marks the workspace busy and returns the epoch the operation belongs to.</summary>
    private int Begin()
    {
        var epoch = _epoch;
        IsBusy = true;
        Error = null;
        Notice = null;
        _broughtBack = false;
        Changed?.Invoke();
        return epoch;
    }

    private void End(int epoch)
    {
        // After a switch the busy flag belongs to the other organization's load.
        if (epoch != _epoch) return;
        IsBusy = false;
        Changed?.Invoke();
    }

    private void OnOrganizationChanged() => SwitchTo(_organizations.OrganizationId);

    /// <summary>
    /// Forgets everything about the previous organization. A page may hear about the switch before this workspace does
    /// and start the load itself, so switching to the organization already being worked on does nothing.
    /// </summary>
    private void SwitchTo(Guid? organizationId)
    {
        if (_organization == organizationId) return;
        _organization = organizationId;
        _ = ForgetStoredAsync();
        _newer = null;
        _epoch++;
        IsBusy = false;
        _loadedOrganization = null;
        _loading = null;
        HasDocument = false;
        ConfigVersion = null;
        UpdatedUtc = null;
        UpdatedBy = null;
        History = [];
        HistoryTotal = 0;
        RestoredFrom = null;
        Notice = null;
        Error = null;
        HasConflict = false;
        Editor.Load(new SettingsDocument());
    }
}
