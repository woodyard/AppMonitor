using System.Net;
using System.Text;
using System.Text.Json;
using Arkimentum.AppMonitor.Api.Contracts;
using Arkimentum.AppMonitor.Web.Services;
using Microsoft.JSInterop;
using Xunit;

namespace Arkimentum.AppMonitor.Web.Tests;

/// <summary>
/// The pending configuration against answers that arrive late: a document is only shown for, and only published to,
/// the organization it was read from, and what is published is what the editor holds at that moment.
/// </summary>
public sealed class ConfigWorkspaceTests
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private readonly Server _server = new();
    private readonly OrganizationState _organizations;
    private readonly ConfigWorkspace _workspace;

    public ConfigWorkspaceTests()
    {
        _server.Stored[A] = Doc(41);
        _server.Stored[B] = Doc(42);
        var http = new HttpClient(_server) { BaseAddress = new Uri("https://api.example/") };
        var api = new AdminApiClient(http);
        _organizations = new OrganizationState(api, new NoStorage());
        _workspace = new ConfigWorkspace(api, _organizations, new CatalogService(http), new DraftStore(new NoStorage()));
    }

    [Fact]
    public async Task A_late_document_of_the_previous_organization_is_dropped()
    {
        await _organizations.EnsureLoadedAsync();
        var release = _server.Hold("GET", A);
        var first = _workspace.EnsureLoadedAsync();
        await _organizations.SelectAsync(B);
        var second = _workspace.EnsureLoadedAsync();
        await second;
        Assert.Equal("42", Interval.TextValue);

        release.SetResult();
        await first;
        Assert.Equal("42", Interval.TextValue);
        Assert.Equal(_server.Version(B), _workspace.ConfigVersion);
        Assert.False(_workspace.IsBusy);
        Assert.False(_workspace.IsDirty);
        Assert.Null(_workspace.Error);

        Interval.TextValue = "99";
        await _workspace.PublishAsync(null);
        Assert.Equal((B, 99), Assert.Single(_server.Puts));
    }

    [Fact]
    public async Task A_late_failure_of_the_previous_organization_is_dropped_and_the_new_load_stays_busy()
    {
        await _organizations.EnsureLoadedAsync();
        var releaseA = _server.Hold("GET", A);
        var first = _workspace.EnsureLoadedAsync();
        await _organizations.SelectAsync(B);
        var releaseB = _server.Hold("GET", B);
        var second = _workspace.EnsureLoadedAsync();

        releaseA.SetException(new HttpRequestException("gone"));
        await first;
        Assert.True(_workspace.IsBusy);
        Assert.Null(_workspace.Error);

        releaseB.SetResult();
        await second;
        Assert.False(_workspace.IsBusy);
        Assert.Equal("42", Interval.TextValue);
    }

    [Fact]
    public async Task A_page_that_hears_about_the_switch_first_keeps_its_load()
    {
        await _organizations.EnsureLoadedAsync();
        // The order of the subscriptions decides who is told first; here the page is.
        var http = new HttpClient(_server) { BaseAddress = new Uri("https://api.example/") };
        var api = new AdminApiClient(http);
        var organizations = new OrganizationState(api, new NoStorage());
        ConfigWorkspace? workspace = null;
        Task load = Task.CompletedTask;
        organizations.Changed += () => load = workspace?.EnsureLoadedAsync() ?? Task.CompletedTask;
        workspace = new ConfigWorkspace(api, organizations, new CatalogService(http), new DraftStore(new NoStorage()));

        await organizations.EnsureLoadedAsync();
        await load;
        await organizations.SelectAsync(B);
        await load;
        Assert.True(workspace.HasDocument);
        Assert.Equal(_server.Version(B), workspace.ConfigVersion);
    }

    [Fact]
    public async Task An_answer_to_a_publish_after_a_switch_changes_nothing_here()
    {
        await LoadAsync();
        Interval.TextValue = "60";
        var release = _server.Hold("PUT", A);
        var publish = _workspace.PublishAsync(null);
        await _organizations.SelectAsync(B);
        await _workspace.EnsureLoadedAsync();
        release.SetResult();
        await publish;

        Assert.Equal((A, 60), Assert.Single(_server.Puts));
        Assert.Equal("42", Interval.TextValue);
        Assert.Equal(_server.Version(B), _workspace.ConfigVersion);
        Assert.Null(_workspace.Notice);
    }

    [Fact]
    public async Task Publishing_waits_for_the_new_organizations_document()
    {
        await LoadAsync();
        Interval.TextValue = "60";
        await _organizations.SelectAsync(B);
        Assert.False(_workspace.HasDocument);
        await _workspace.PublishAsync(null);
        Assert.Empty(_server.Puts);
    }

    [Fact]
    public async Task Publishing_over_a_newer_version_sends_what_the_editor_holds_now()
    {
        await LoadAsync();
        Interval.TextValue = "60";
        _server.PublishElsewhere(A, Doc(50));
        await _workspace.PublishAsync("first");
        Assert.True(_workspace.HasConflict);
        Assert.Empty(_server.Puts);

        Interval.TextValue = "70";   // edited after the conflict was reported
        Assert.True(_workspace.CanPublishOver);
        await _workspace.ResolveWithMineAsync("second");
        Assert.Equal((A, 70), Assert.Single(_server.Puts));
        Assert.False(_workspace.HasConflict);
        Assert.False(_workspace.IsDirty);
        Assert.Equal("70", Interval.TextValue);
    }

    [Fact]
    public async Task A_document_with_problems_is_not_published_over_a_newer_version()
    {
        await LoadAsync();
        Interval.TextValue = "60";
        _server.PublishElsewhere(A, Doc(50));
        await _workspace.PublishAsync(null);
        Interval.TextValue = "not a number";
        Assert.False(_workspace.CanPublishOver);
        await _workspace.ResolveWithMineAsync(null);
        Assert.Empty(_server.Puts);
        Assert.True(_workspace.HasConflict);
    }

    [Fact]
    public async Task Another_publish_in_between_is_a_conflict_again()
    {
        await LoadAsync();
        Interval.TextValue = "60";
        _server.PublishElsewhere(A, Doc(50));
        await _workspace.PublishAsync(null);
        var release = _server.Hold("PUT", A);
        var resolve = _workspace.ResolveWithMineAsync(null);
        _server.PublishElsewhere(A, Doc(55));
        release.SetResult();
        await resolve;
        Assert.True(_workspace.HasConflict);
        Assert.Equal("60", Interval.TextValue);

        await _workspace.ResolveWithTheirsAsync();
        Assert.False(_workspace.HasConflict);
        Assert.False(_workspace.IsDirty);
        Assert.Equal("55", Interval.TextValue);
    }

    [Fact]
    public async Task An_edit_made_while_publishing_stays_pending()
    {
        await LoadAsync();
        Interval.TextValue = "60";
        var release = _server.Hold("PUT", A);
        var publish = _workspace.PublishAsync(null);
        Assert.True(_workspace.IsBusy);
        Interval.TextValue = "75";
        await _workspace.PublishAsync(null);   // a second click while busy
        release.SetResult();
        await publish;

        Assert.Equal((A, 60), Assert.Single(_server.Puts));
        Assert.Equal("75", Interval.TextValue);
        Assert.True(_workspace.IsDirty);

        await _workspace.PublishAsync(null);
        Assert.Equal((A, 75), _server.Puts[^1]);
        Assert.False(_workspace.IsDirty);
    }

    [Fact]
    public async Task Restoring_an_old_version_does_not_replace_unpublished_changes_unasked()
    {
        await LoadAsync();
        Interval.TextValue = "60";
        Assert.False(await _workspace.RestoreAsync(7));
        Assert.Equal("60", Interval.TextValue);
        Assert.Null(_workspace.RestoredFrom);

        Assert.True(await _workspace.RestoreAsync(7, discardChanges: true));
        Assert.Equal("30", Interval.TextValue);
        Assert.Equal("7-restored", _workspace.RestoredFrom);
    }

    [Fact]
    public async Task Restoring_an_old_version_into_an_untouched_editor_asks_nothing()
    {
        await LoadAsync();
        Assert.True(await _workspace.RestoreAsync(7));
        Assert.Equal("30", Interval.TextValue);
        Assert.True(_workspace.IsDirty);
        Assert.Empty(_server.Puts);
    }

    [Fact]
    public async Task Re_reading_the_account_keeps_the_selected_organization()
    {
        await _organizations.EnsureLoadedAsync();
        await _organizations.SelectAsync(B);
        await _organizations.ReloadAsync();
        Assert.Equal(B, _organizations.OrganizationId);
    }

    private Editing.SettingRow Interval => _workspace.Editor.GlobalRows.Single(r => r.Name == "ScanIntervalMinutes");

    private async Task LoadAsync()
    {
        await _organizations.EnsureLoadedAsync();
        await _workspace.EnsureLoadedAsync();
        Assert.Equal("41", Interval.TextValue);
    }

    private static SettingsDocument Doc(int minutes)
    {
        var document = new SettingsDocument();
        document.Global["ScanIntervalMinutes"] = SettingValue.From(minutes);
        return document;
    }

    /// <summary>The two organizations' configurations, with answers that can be held back.</summary>
    internal sealed class Server : HttpMessageHandler
    {
        private readonly Dictionary<Guid, int> _versions = new() { [A] = 1, [B] = 1 };
        private readonly Dictionary<(string, Guid), TaskCompletionSource> _held = [];

        public Dictionary<Guid, SettingsDocument> Stored { get; } = [];
        public List<(Guid Organization, int Minutes)> Puts { get; } = [];

        /// <summary>What the browser finds instead of an access token, or the server's refusal of the one it has.</summary>
        public Func<HttpResponseMessage>? NoToken { get; set; }

        public string User { get; set; } = "admin@contoso.example";

        public string Version(Guid organization) => $"{_versions[organization]}-{organization.ToString("N")[..8]}";

        /// <summary>Holds back the next answer to this request.</summary>
        public TaskCompletionSource Hold(string method, Guid organization) =>
            _held[(method, organization)] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void PublishElsewhere(Guid organization, SettingsDocument document)
        {
            Stored[organization] = document;
            _versions[organization]++;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/catalog.json", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (NoToken is { } refuse) return refuse();
            if (path.EndsWith("/admin/me", StringComparison.Ordinal))
                return Json(new AdminMeResponse
                {
                    TenantId = "11111111-0000-0000-0000-000000000000",
                    UserPrincipalName = User,
                    Organizations = [new OrganizationSummary { OrganizationId = A, Name = "A" }, new OrganizationSummary { OrganizationId = B, Name = "B" }],
                });
            if (path.EndsWith("/history/7", StringComparison.Ordinal))
                return Json(new OrganizationConfigResponse { OrganizationId = A, ConfigVersion = "7-restored", Settings = Doc(30) });
            if (path.Contains("history", StringComparison.Ordinal)) return Json(new PagedResult<ConfigHistoryEntry> { Items = [] });

            var organization = path.Contains(A.ToString(), StringComparison.OrdinalIgnoreCase) ? A : B;
            if (_held.Remove((request.Method.Method, organization), out var gate)) await gate.Task;

            if (request.Method == HttpMethod.Put)
            {
                var body = JsonSerializer.Deserialize<OrganizationConfigUpdateRequest>(await request.Content!.ReadAsStringAsync(ct), CloudJson.Options)!;
                if (body.BaseConfigVersion != Version(organization))
                    return Json(new ApiError { Code = "config_version_conflict", Message = "newer" }, HttpStatusCode.Conflict);
                Puts.Add((organization, int.Parse(body.Settings.Global["ScanIntervalMinutes"].ToString()!)));
                PublishElsewhere(organization, body.Settings);
            }
            return Json(new OrganizationConfigResponse { OrganizationId = organization, ConfigVersion = Version(organization), Settings = Stored[organization] });
        }

        internal static HttpResponseMessage Json<T>(T value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value, CloudJson.Options), Encoding.UTF8, "application/json") };
    }

    /// <summary>A browser that blocks localStorage.</summary>
    private sealed class NoStorage : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new InvalidOperationException("blocked");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new InvalidOperationException("blocked");
    }
}
