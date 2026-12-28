using System.Net;
using Arkimentum.AppMonitor.Api.Contracts;
using Arkimentum.AppMonitor.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Xunit;
using Server = Arkimentum.AppMonitor.Web.Tests.ConfigWorkspaceTests.Server;

namespace Arkimentum.AppMonitor.Web.Tests;

/// <summary>What becomes of the console, and of unpublished changes, when the sign-in runs out.</summary>
public sealed class SignInExpiryTests
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private readonly Server _server = new();

    public SignInExpiryTests()
    {
        _server.Stored[A] = Doc(41);
        _server.Stored[B] = Doc(42);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_load_that_failed_is_tried_again(bool signInExpired)
    {
        var api = new AdminApiClient(new HttpClient(_server) { BaseAddress = new Uri("https://api.example/") });
        var organizations = new OrganizationState(api, new BlockedStorage());
        _server.NoToken = signInExpired ? NoAccessToken : () => throw new HttpRequestException("offline");
        await organizations.EnsureLoadedAsync();
        Assert.False(organizations.IsLoaded);
        Assert.NotNull(organizations.Error);

        _server.NoToken = null;
        await organizations.EnsureLoadedAsync();
        Assert.True(organizations.IsLoaded);
        Assert.Null(organizations.Error);
    }

    [Fact]
    public async Task A_missing_token_reads_like_the_servers_refusal_of_one()
    {
        var api = new AdminApiClient(new HttpClient(_server) { BaseAddress = new Uri("https://api.example/") });
        _server.NoToken = NoAccessToken;

        var requests = new Func<Task>[]
        {
            () => api.GetMeAsync(),
            () => api.GetConfigAsync(A),
            () => api.PutConfigAsync(A, new SettingsDocument(), null, null),
            () => api.DeleteDeviceAsync(A, Guid.NewGuid()),
        };
        foreach (var request in requests)
        {
            var failure = await Assert.ThrowsAsync<ApiException>(request);
            Assert.True(failure.IsUnauthorized);
            Assert.Equal("Your sign-in has expired. Sign in again to continue.", ApiException.Describe(failure));
        }
    }

    [Fact]
    public async Task The_shell_offers_a_sign_in_until_a_request_gets_through_again()
    {
        var api = new AdminApiClient(new HttpClient(_server) { BaseAddress = new Uri("https://api.example/") });
        var changes = new List<bool>();
        api.SignInExpiredChanged += () => changes.Add(api.IsSignInExpired);

        _server.NoToken = () => Server.Json(new ApiError { Code = "forbidden", Message = "no" }, HttpStatusCode.Forbidden);
        await Assert.ThrowsAsync<ApiException>(() => api.GetMeAsync());
        Assert.False(api.IsSignInExpired);   // the sign-in is fine, the access is not

        _server.NoToken = () => Server.Json(new ApiError { Code = "unauthorized", Message = "expired" }, HttpStatusCode.Unauthorized);
        await Assert.ThrowsAsync<ApiException>(() => api.GetMeAsync());
        await Assert.ThrowsAsync<ApiException>(() => api.GetConfigAsync(A));
        _server.NoToken = null;
        await api.GetMeAsync();
        Assert.Equal([true, false], changes);
    }

    [Fact]
    public async Task Unpublished_changes_are_back_after_signing_in_again()
    {
        _server.Stored[A].Global["FromANewerConsole"] = SettingValue.From("kept");
        var before = await OpenAsync();
        before.Workspace.Editor.AddFromInventory(new OrganizationInventoryItem { DisplayName = "Contoso Tool", WingetId = "Contoso.Tool" });
        Interval(before).TextValue = "not a number yet";
        _server.NoToken = NoAccessToken;
        await before.Workspace.PublishAsync(null);
        await before.Workspace.ReloadAsync();   // refused as well, and must not cost the changes either
        Assert.True(before.Workspace.HoldsUnstoredChanges);
        Assert.True(await before.Workspace.PrepareForSignInAsync());
        Assert.False(before.Workspace.HoldsUnstoredChanges);   // the browser need not ask

        _server.NoToken = null;
        var after = await OpenAsync();
        Assert.True(after.Workspace.IsDirty);
        Assert.Equal("not a number yet", Interval(after).TextValue);
        Assert.True(after.Workspace.Editor.Exists("Contoso.Tool"));
        Assert.Equal("Changes kept", after.Workspace.NoticeTitle);
        Assert.False(after.Workspace.HasConflict);
        Assert.Empty(_tab.Session);

        Interval(after).TextValue = "60";
        await after.Workspace.PublishAsync(null);
        Assert.Equal((A, 60), Assert.Single(_server.Puts));
        Assert.Equal("kept", _server.Stored[A].Global["FromANewerConsole"].AsString());
        Assert.Equal("Published", after.Workspace.NoticeTitle);
        Assert.False((await OpenAsync()).Workspace.IsDirty);
    }

    [Fact]
    public async Task Changes_made_on_an_older_version_come_back_as_a_conflict()
    {
        await LeaveWithAsync("60");
        _server.PublishElsewhere(A, Doc(50));

        var after = await OpenAsync();
        Assert.Equal("60", Interval(after).TextValue);
        Assert.True(after.Workspace.HasConflict);
        await after.Workspace.PublishAsync(null);   // the ordinary button does not overwrite it either
        Assert.Empty(_server.Puts);
        Assert.True(after.Workspace.HasConflict);

        await after.Workspace.ResolveWithMineAsync(null);
        Assert.Equal((A, 60), Assert.Single(_server.Puts));
        Assert.False(after.Workspace.HasConflict);
    }

    [Fact]
    public async Task Discarding_them_leaves_the_newer_version_ready_to_edit()
    {
        await LeaveWithAsync("60");
        _server.PublishElsewhere(A, Doc(50));

        var after = await OpenAsync();
        after.Workspace.Discard();
        Assert.Equal("50", Interval(after).TextValue);
        Assert.Equal(_server.Version(A), after.Workspace.ConfigVersion);
        Interval(after).TextValue = "55";
        await after.Workspace.PublishAsync(null);
        Assert.Equal((A, 55), Assert.Single(_server.Puts));
    }

    [Fact]
    public async Task Changes_somebody_has_published_by_now_are_no_longer_pending()
    {
        await LeaveWithAsync("60");
        _server.PublishElsewhere(A, Doc(60));

        var after = await OpenAsync();
        Assert.False(after.Workspace.IsDirty);
        Assert.False(after.Workspace.HasConflict);
        Assert.Equal(_server.Version(A), after.Workspace.ConfigVersion);
        Assert.Empty(_tab.Session);
    }

    [Fact]
    public async Task Another_account_is_not_shown_them()
    {
        await LeaveWithAsync("60");
        _server.User = "other@contoso.example";
        var other = await OpenAsync();
        Assert.Equal("41", Interval(other).TextValue);
        Assert.False(other.Workspace.IsDirty);

        _server.User = "Admin@Contoso.example";
        Assert.Equal("60", Interval(await OpenAsync()).TextValue);
    }

    [Fact]
    public async Task Another_organization_is_not_given_them()
    {
        await LeaveWithAsync("60");
        _tab.Session.Remove("appmonitor.organizationId");
        _tab.Local["appmonitor.organizationId"] = B.ToString();
        var after = await OpenAsync();
        Assert.Equal(B, after.Organizations.OrganizationId);
        Assert.Equal("42", Interval(after).TextValue);

        await after.Organizations.SelectAsync(A);
        await after.Workspace.EnsureLoadedAsync();
        Assert.Equal("60", Interval(after).TextValue);
    }

    [Fact]
    public async Task The_tab_comes_back_to_its_own_organization()
    {
        await LeaveWithAsync("60");
        _tab.Local["appmonitor.organizationId"] = B.ToString();   // chosen in another tab meanwhile

        Assert.Equal(A, (await OpenAsync()).Organizations.OrganizationId);
        Assert.Equal(B, (await OpenAsync()).Organizations.OrganizationId);   // once: afterwards the remembered one counts again
    }

    [Fact]
    public async Task A_page_without_the_configuration_brings_them_back_too()
    {
        await LeaveWithAsync("60");
        var after = await OpenAsync(loadConfiguration: false);
        await after.Workspace.LoadStoredChangesAsync();
        Assert.Equal("60", Interval(after).TextValue);

        var next = await OpenAsync(loadConfiguration: false);
        await next.Workspace.LoadStoredChangesAsync();
        Assert.False(next.Workspace.HasDocument);   // nothing is waiting, so nothing is loaded
    }

    [Theory]
    [InlineData("return")]
    [InlineData("discard")]
    [InlineData("publish")]
    [InlineData("reload")]
    [InlineData("switch")]
    public async Task A_sign_in_that_did_not_happen_leaves_no_old_copy(string next)
    {
        var console = await LeaveWithAsync("60");
        switch (next)
        {
            case "return": await console.Workspace.ReturnedFromSignInAsync(); break;
            case "discard": console.Workspace.Discard(); break;
            case "publish": await console.Workspace.PublishAsync(null); break;
            case "reload": await console.Workspace.ReloadAsync(); break;
            case "switch": await console.Organizations.SelectAsync(B); break;
        }
        Assert.DoesNotContain(_tab.Session.Keys, k => k.StartsWith("appmonitor.draft.", StringComparison.Ordinal));
        if (next != "return") return;
        Assert.Equal("60", Interval(console).TextValue);
        Assert.True(console.Workspace.HoldsUnstoredChanges);
    }

    [Fact]
    public async Task Without_storage_the_changes_are_not_left_behind_unasked()
    {
        var console = await OpenAsync();
        Interval(console).TextValue = "60";
        _tab.Blocked = true;
        Assert.False(await console.Workspace.PrepareForSignInAsync());
        Assert.True(console.Workspace.HoldsUnstoredChanges);
        Assert.Equal("60", Interval(console).TextValue);

        console.Workspace.Discard();
        Assert.True(await console.Workspace.PrepareForSignInAsync());
    }

    [Fact]
    public async Task A_stored_copy_that_cannot_be_read_is_passed_over()
    {
        await LeaveWithAsync("60");
        var key = _tab.Session.Keys.Single(k => k.StartsWith("appmonitor.draft.", StringComparison.Ordinal));
        _tab.Session[key] = "{ not json";
        var after = await OpenAsync();
        Assert.Equal("41", Interval(after).TextValue);
        Assert.Null(after.Workspace.Error);
    }

    private readonly Tab _tab = new();

    private sealed record Console(OrganizationState Organizations, ConfigWorkspace Workspace);

    /// <summary>The page (re)loaded in the same tab: everything is new except what the browser stored.</summary>
    private async Task<Console> OpenAsync(bool loadConfiguration = true)
    {
        var http = new HttpClient(_server, disposeHandler: false) { BaseAddress = new Uri("https://api.example/") };
        var api = new AdminApiClient(http);
        var organizations = new OrganizationState(api, _tab);
        var workspace = new ConfigWorkspace(api, organizations, new CatalogService(http), new DraftStore(_tab));
        await organizations.EnsureLoadedAsync();
        if (loadConfiguration) await workspace.EnsureLoadedAsync();
        return new Console(organizations, workspace);
    }

    private async Task<Console> LeaveWithAsync(string minutes)
    {
        var console = await OpenAsync();
        Interval(console).TextValue = minutes;
        Assert.True(await console.Workspace.PrepareForSignInAsync());
        return console;
    }

    private static Editing.SettingRow Interval(Console console) => console.Workspace.Editor.GlobalRows.Single(r => r.Name == "ScanIntervalMinutes");

    private static SettingsDocument Doc(int minutes) => new() { Global = { ["ScanIntervalMinutes"] = SettingValue.From(minutes) } };

    /// <summary>What one browser tab stores.</summary>
    private sealed class Tab : Microsoft.JSInterop.IJSRuntime
    {
        public Dictionary<string, string> Session { get; } = [];
        public Dictionary<string, string> Local { get; } = [];
        public bool Blocked { get; set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (Blocked) throw new InvalidOperationException("blocked");
            var store = identifier.StartsWith("sessionStorage.", StringComparison.Ordinal) ? Session : Local;
            var key = (string)args![0]!;
            switch (identifier.Split('.')[1])
            {
                case "getItem": return new ValueTask<TValue>((TValue)(object?)store.GetValueOrDefault(key)!);
                case "setItem": store[key] = (string)args[1]!; break;
                case "removeItem": store.Remove(key); break;
                default: throw new InvalidOperationException(identifier);
            }
            return new ValueTask<TValue>(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<TValue>(identifier, args);
    }

    internal static HttpResponseMessage NoAccessToken() => throw new AccessTokenNotAvailableException(
        new Navigation(), new AccessTokenResult(AccessTokenResultStatus.RequiresRedirect, new AccessToken(), "authentication/login", null), ["api://x/admin"]);

    private sealed class Navigation : NavigationManager
    {
        public Navigation() => Initialize("https://console.example/", "https://console.example/devices");
    }

    /// <summary>A browser that blocks storage.</summary>
    private sealed class BlockedStorage : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new InvalidOperationException("blocked");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new InvalidOperationException("blocked");
    }
}
