using Arkimentum.AppMonitor.Api.Contracts;
using Microsoft.JSInterop;

namespace Arkimentum.AppMonitor.Web.Services;

/// <summary>
/// Who is signed in and which organization they are looking at.
///
/// <para>
/// The choice is remembered in <c>localStorage</c>, because an administrator who manages several organizations
/// comes back to the same one every morning. One organization selects itself; a remembered id that the signed-in
/// account can no longer see falls back to the first one it can.
/// </para>
/// </summary>
public sealed class OrganizationState
{
    private const string StorageKey = "appmonitor.organizationId";

    private readonly AdminApiClient _api;
    private readonly IJSRuntime _js;
    private Task? _loading;

    public OrganizationState(AdminApiClient api, IJSRuntime js)
    {
        _api = api;
        _js = js;
    }

    /// <summary>Raised when the signed-in user or the selected organization changed.</summary>
    public event Action? Changed;

    public AdminMeResponse? Me { get; private set; }

    public IReadOnlyList<OrganizationSummary> Organizations => Me?.Organizations ?? [];

    public OrganizationSummary? Current { get; private set; }

    public Guid? OrganizationId => Current?.OrganizationId;

    public string OrganizationName => Current?.Name ?? "No organization";

    public bool IsGlobalAdmin => Me?.IsGlobalAdmin ?? false;

    /// <summary>The account has no organization at all - a global administrator has to create one first.</summary>
    public bool HasNoOrganizations => Me is not null && Organizations.Count == 0;

    /// <summary>Set when <c>/admin/me</c> failed; the shell shows it instead of a page.</summary>
    public string? Error { get; private set; }

    public bool IsLoaded => Me is not null;

    /// <summary>
    /// The signed-in account, in the form unpublished changes are filed under while signing in again. Outlives a
    /// re-read of <c>/admin/me</c> that failed.
    /// </summary>
    public string? Account { get; private set; }

    /// <summary>
    /// Calls <c>/admin/me</c> once per sign-in. Concurrent callers join the call in flight; one that failed is not kept,
    /// so the next page tries again.
    /// </summary>
    public Task EnsureLoadedAsync()
    {
        if (_loading is null || (_loading.IsCompleted && Me is null)) _loading = LoadAsync();
        return _loading;
    }

    /// <summary>Forgets everything and re-reads <c>/admin/me</c> (after creating an organization, for instance).</summary>
    public Task ReloadAsync()
    {
        _loading = null;
        Me = null;
        return EnsureLoadedAsync();
    }

    private async Task LoadAsync()
    {
        Error = null;
        try
        {
            Me = await _api.GetMeAsync().ConfigureAwait(false);
            Account = $"{Me.TenantId}/{Me.UserPrincipalName}".ToLowerInvariant();
            var remembered = await ReadKeptForSignInAsync().ConfigureAwait(false) ?? await ReadRememberedAsync().ConfigureAwait(false);
            // A re-read keeps the organization on screen; the remembered one is for the first load.
            Current = Organizations.FirstOrDefault(o => o.OrganizationId == Current?.OrganizationId)
                      ?? Organizations.FirstOrDefault(o => o.OrganizationId == remembered)
                      ?? Organizations.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Error = ApiException.Describe(ex);
        }
        Changed?.Invoke();
    }

    /// <summary>Selects an organization and remembers it. Ignores an id the account cannot see.</summary>
    public async Task SelectAsync(Guid organizationId)
    {
        var organization = Organizations.FirstOrDefault(o => o.OrganizationId == organizationId);
        if (organization is null || organization.OrganizationId == Current?.OrganizationId) return;
        Current = organization;
        // First tell the pages, then remember: nobody may work on with the previous organization's data meanwhile.
        Changed?.Invoke();
        await WriteRememberedAsync(organizationId).ConfigureAwait(false);
    }

    /// <summary>Replaces the summary of the current organization after something changed its counters.</summary>
    public void Refresh(OrganizationSummary summary)
    {
        if (Me is null) return;
        var index = Me.Organizations.FindIndex(o => o.OrganizationId == summary.OrganizationId);
        if (index >= 0) Me.Organizations[index] = summary;
        else Me.Organizations.Add(summary);
        if (Current?.OrganizationId == summary.OrganizationId) Current = summary;
        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- localStorage
    // Storage can be blocked outright (private windows, "block all cookies"), and a read that throws must not take
    // the console down with it - the choice is a convenience, not state the console depends on.

    private async Task<Guid?> ReadRememberedAsync()
    {
        try
        {
            var value = await _js.InvokeAsync<string?>("localStorage.getItem", StorageKey).ConfigureAwait(false);
            return Guid.TryParse(value, out var id) ? id : null;
        }
        catch { return null; }
    }

    private async Task WriteRememberedAsync(Guid organizationId)
    {
        try { await _js.InvokeVoidAsync("localStorage.setItem", StorageKey, organizationId.ToString()).ConfigureAwait(false); }
        catch { /* nothing to do: the choice simply is not remembered */ }
    }

    /// <summary>
    /// Before leaving to sign in again: this tab comes back to the organization it shows now. The remembered one is
    /// shared by all tabs, and another tab may have chosen a different one since.
    /// </summary>
    public async Task KeepSelectionForSignInAsync()
    {
        if (OrganizationId is not { } id) return;
        try { await _js.InvokeVoidAsync("sessionStorage.setItem", StorageKey, id.ToString()).ConfigureAwait(false); }
        catch { /* the remembered one will have to do */ }
    }

    private async Task<Guid?> ReadKeptForSignInAsync()
    {
        try
        {
            var value = await _js.InvokeAsync<string?>("sessionStorage.getItem", StorageKey).ConfigureAwait(false);
            if (value is null) return null;
            await _js.InvokeVoidAsync("sessionStorage.removeItem", StorageKey).ConfigureAwait(false);
            return Guid.TryParse(value, out var id) ? id : null;
        }
        catch { return null; }
    }
}
