using System.Text.Json;
using System.Text.Json.Serialization;
using Arkimentum.AppMonitor.Api.Contracts;
using Microsoft.JSInterop;

namespace Arkimentum.AppMonitor.Web.Services;

/// <summary>
/// Unpublished changes, and the version they were made on. The document travels as its own JSON text, in the form
/// that also works for a configuration file.
/// </summary>
public sealed record PendingDraft(string? BaseVersion, DateTimeOffset? UpdatedUtc, string? UpdatedBy, string? RestoredFrom, string Document);

/// <summary>Source-generated: the published site is trimmed, and reflection would be a failure only the browser sees.</summary>
[JsonSerializable(typeof(PendingDraft))]
internal sealed partial class DraftJson : JsonSerializerContext;

/// <summary>
/// Carries unpublished changes across signing in again, which leaves the page. In <c>sessionStorage</c>: this tab only,
/// and gone when it is closed. Filed under organization and account, so nobody is shown the changes of another.
/// </summary>
public sealed class DraftStore
{
    private readonly IJSRuntime _js;

    public DraftStore(IJSRuntime js) => _js = js;

    // Not "Microsoft.AspNetCore.Components.WebAssembly.Authentication...": the sign-in clears everything of that name.
    private static string Key(Guid organizationId, string account) => $"appmonitor.draft.{organizationId}.{account}";

    /// <summary>False when the browser would not store it (storage blocked or full).</summary>
    public async Task<bool> SaveAsync(Guid organizationId, string account, PendingDraft draft)
    {
        try
        {
            var json = JsonSerializer.Serialize(draft, DraftJson.Default.PendingDraft);
            await _js.InvokeVoidAsync("sessionStorage.setItem", Key(organizationId, account), json).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
    }

    /// <summary>The stored changes; null when there are none, or none that can be read.</summary>
    public async Task<(PendingDraft Draft, SettingsDocument Document)?> ReadAsync(Guid organizationId, string account)
    {
        try
        {
            var json = await _js.InvokeAsync<string?>("sessionStorage.getItem", Key(organizationId, account)).ConfigureAwait(false);
            if (string.IsNullOrEmpty(json) || JsonSerializer.Deserialize(json, DraftJson.Default.PendingDraft) is not { } draft) return null;
            return (draft, SettingsDocument.FromJson(draft.Document));
        }
        catch { return null; }
    }

    public async Task RemoveAsync(Guid organizationId, string account)
    {
        try { await _js.InvokeVoidAsync("sessionStorage.removeItem", Key(organizationId, account)).ConfigureAwait(false); }
        catch { /* blocked storage holds nothing either */ }
    }
}
