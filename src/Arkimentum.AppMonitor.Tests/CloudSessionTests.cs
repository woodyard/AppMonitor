using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Arkimentum.AppMonitor.Admin.Services;
using Arkimentum.AppMonitor.Cloud;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// The admin console's session with two servers: whatever is acquired or answered for one of them never reaches the other.
/// Each token names the client id it was acquired for, and each server records the tokens it was sent.
/// </summary>
public sealed class CloudSessionTests : IDisposable
{
    private readonly Servers _servers = new();
    private readonly Authenticator _authenticator = new();
    private readonly Host _host = new();
    private readonly CloudSession _session;

    public CloudSessionTests()
    {
        _session = new CloudSession(NullLogger<CloudSession>.Instance, _servers, _authenticator, _host);
        _servers.Add("a");
        _servers.Add("b");
    }

    [Fact]
    public async Task A_server_that_does_not_answer_does_not_inherit_the_previous_sign_in_configuration()
    {
        await ConnectAndSignInAsync("a");
        Assert.True(_session.IsSignedIn);
        Assert.NotNull(_session.Organization);

        var changes = 0;
        _session.Changed += () => changes++;
        _servers["b"].AuthConfig = () => throw new HttpRequestException("no answer");
        await Assert.ThrowsAnyAsync<Exception>(() => _session.ConnectAsync("https://b.example", default));

        Assert.Equal("https://b.example", _session.ServerUrl);
        Assert.Null(_session.AuthConfig);
        Assert.Null(_session.Me);
        Assert.Null(_session.Organization);
        Assert.False(_session.IsSignedIn);
        Assert.True(changes > 0);

        // Signing in and calling the API are refused before anything is asked for or sent.
        var acquired = _authenticator.Acquired;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _session.SignInAsync(true, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _session.GetOrganizationsAsync(default));
        Assert.Equal(acquired, _authenticator.Acquired);
        Assert.Empty(_servers["b"].Tokens);
        Assert.Equal(["https://a.example"], _host.Remembered);
    }

    [Fact]
    public async Task A_late_sign_in_configuration_is_not_stored_for_the_next_server()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>();
        _servers["a"].AuthConfig = () => late.Task;
        var connecting = _session.ConnectAsync("https://a.example", default);
        await _session.ConnectAsync("https://b.example", default);

        late.SetResult(Server.Config("a"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);

        Assert.Equal("client-b", _session.AuthConfig!.ClientId);
        Assert.Equal(["https://b.example"], _host.Remembered);
        await _session.SignInAsync(false, default);
        Assert.Equal(["Bearer token-client-b"], _servers["b"].Tokens);
        Assert.Empty(_servers["a"].Tokens);
    }

    [Fact]
    public async Task A_sign_in_that_ends_after_the_switch_does_not_sign_in_to_the_next_server()
    {
        await _session.ConnectAsync("https://a.example", default);
        _authenticator.Hold = new TaskCompletionSource();
        var signingIn = _session.SignInAsync(true, default);
        await _session.ConnectAsync("https://b.example", default);
        _authenticator.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signingIn);

        Assert.False(_session.IsSignedIn);
        Assert.Null(_session.Me);
        await _session.GetOrganizationsAsync(default);
        Assert.Equal(["Bearer token-client-b"], _servers["b"].Tokens);
    }

    [Fact]
    public async Task A_call_whose_token_comes_after_the_switch_goes_to_the_server_it_was_meant_for()
    {
        _authenticator.Lifetime = TimeSpan.FromMinutes(1); // every call refreshes the token
        await ConnectAndSignInAsync("a");
        _authenticator.Hold = new TaskCompletionSource();
        var call = _session.GetOrganizationsAsync(default);
        await _session.ConnectAsync("https://b.example", default);
        _authenticator.Release();
        await call;

        Assert.All(_servers["a"].Tokens, t => Assert.Equal("Bearer token-client-a", t));
        Assert.Empty(_servers["b"].Tokens);
        Assert.False(_session.IsSignedIn);
    }

    [Fact]
    public async Task Signing_out_keeps_the_server_and_a_late_refresh_does_not_sign_in_again()
    {
        _authenticator.Lifetime = TimeSpan.FromMinutes(1);
        await ConnectAndSignInAsync("a");
        _authenticator.Hold = new TaskCompletionSource();
        var signingIn = _session.SignInAsync(false, default);
        await _session.SignOutAsync(default);
        _authenticator.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signingIn);

        Assert.False(_session.IsSignedIn);
        Assert.Null(_session.Organization);
        Assert.Equal("client-a", _session.AuthConfig!.ClientId);
        await _session.SignInAsync(false, default);
        Assert.True(_session.IsSignedIn);
    }

    [Fact]
    public async Task Connecting_to_the_same_server_again_keeps_the_sign_in()
    {
        await ConnectAndSignInAsync("a");
        await _session.ConnectAsync("a.example/", default);
        Assert.True(_session.IsSignedIn);
        Assert.Equal(1, _servers.Created);
    }

    /// <summary>What the Connect page asks before it takes the session away from the organization being edited.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Leaving_the_organization_is_asked_about_and_staying_is_not(bool answer)
    {
        var asked = 0;
        var guard = new OrganizationLeaveGuard(_session, () => { asked++; return answer; });
        Assert.True(guard.MayConnect("https://a.example"));   // nothing to leave yet
        await ConnectAndSignInAsync("a");
        var current = _session.OrganizationId!.Value;

        Assert.True(guard.MaySelect(current));
        Assert.True(guard.MayConnect("https://a.example"));
        Assert.True(guard.MayConnect(" A.example/ "));   // as somebody may type it
        Assert.False(_session.LeavesServer("https://a.example//"));
        Assert.Equal(0, asked);

        Assert.Equal(answer, guard.MaySelect(Guid.NewGuid()));
        Assert.Equal(answer, guard.MayConnect("https://b.example"));
        Assert.Equal(answer, guard.MayCreate());
        Assert.Equal(answer, guard.MaySignOut());
        Assert.Equal(4, asked);
        Assert.Equal(current, _session.OrganizationId);   // asking changes nothing
    }

    [Fact]
    public async Task Signing_in_again_with_another_only_organization_does_not_leave_the_first_by_itself()
    {
        await ConnectAndSignInAsync("a");
        var current = _session.OrganizationId;

        var me = await _session.SignInAsync(false, default);   // the test server has a new organization every time

        Assert.NotEqual(current, Assert.Single(me.Organizations).OrganizationId);
        Assert.Equal(current, _session.OrganizationId);
    }

    [Theory]
    [InlineData("https://a.example")]
    [InlineData("A.example/")]
    [InlineData("https://b.example")]
    [InlineData("http://a.example")]
    [InlineData("")]
    [InlineData("not a : server")]
    public async Task What_is_said_to_leave_the_server_is_what_leaves_the_organization(string url)
    {
        await ConnectAndSignInAsync("a");
        var leaves = _session.LeavesServer(url);
        try { await _session.ConnectAsync(url, default); }
        catch (Exception) { /* a server that is not there: the organization is left all the same */ }
        Assert.Equal(leaves, _session.OrganizationId is null);
    }

    /// <summary>
    /// The page itself is WPF's and not compiled into these tests, so its source is read: every method that takes the
    /// session elsewhere asks first. Only the restore at the start does not; there is nothing to lose yet.
    /// </summary>
    [Fact]
    public void Every_way_out_on_the_connect_page_asks_first()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Arkimentum.AppMonitor.slnx"))) folder = folder.Parent;
        Assert.NotNull(folder);
        var source = File.ReadAllText(Path.Combine(folder.FullName, "src", "Arkimentum.AppMonitor.Admin", "ViewModels", "CloudConnectViewModel.cs"));

        var methods = Regex.Split(source, @"(?m)^    (?=(?:public|private)[^=;\r\n]*\)\s*$)").Skip(1);
        var leaving = new List<string>();
        foreach (var method in methods)
        {
            var name = Regex.Match(method, @"(\w+)\(").Groups[1].Value;
            var way = Regex.Match(method, @"_session\.(ConnectAsync|SelectOrganization|SignOutAsync|CreateOrganizationAsync)\(");
            if (!way.Success || name == "RestoreAsync") continue;
            leaving.Add(name);
            Assert.True(Regex.Match(method[..way.Index], @"!_leaving\.May\w+\(").Success, $"{name} does not ask before {way.Value}…)");
        }
        Assert.Equal(["Connect", "CreateOrganization", "SignIn", "SignOut", "UseSelected"], leaving.Order(StringComparer.Ordinal));
    }

    private async Task ConnectAndSignInAsync(string server)
    {
        await _session.ConnectAsync($"https://{server}.example", default);
        await _session.SignInAsync(false, default);
    }

    public void Dispose() => _session.Dispose();

    private sealed class Host : ICloudSessionHost
    {
        public List<string> Remembered { get; } = [];
        public string? ProxyUrl => null;
        public void RememberServer(string serverUrl) => Remembered.Add(serverUrl);
        public void OnUiThread(Action action) => action();
    }

    private sealed class Authenticator : IAuthenticator
    {
        public TaskCompletionSource? Hold { get; set; }
        public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(1);
        public int Acquired { get; private set; }
        public string? SignedInAccount => null;

        public async Task<AuthToken> AcquireTokenAsync(AuthConfigResponse config, bool allowInteractive, CancellationToken ct)
        {
            Acquired++;
            if (Hold is { } hold) await hold.Task;
            return new AuthToken("token-" + config.ClientId, null, DateTimeOffset.UtcNow + Lifetime);
        }

        public void Release()
        {
            var hold = Hold!;
            Hold = null;
            hold.SetResult();
        }

        public Task SignOutAsync(AuthConfigResponse? config, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Servers : ICloudClientFactory
    {
        private readonly Dictionary<string, Server> _all = [];
        public int Created { get; private set; }
        public Server this[string name] => _all[$"https://{name}.example"];
        public void Add(string name) => _all[$"https://{name}.example"] = new Server(name);

        public CloudClient Create(string serverUrl, string? proxyUrl)
        {
            Created++;
            return new CloudClient(NullLogger<CloudClient>.Instance, serverUrl, proxyUrl, _all[serverUrl]);
        }
    }

    private sealed class Server(string name) : HttpMessageHandler
    {
        public Func<Task<HttpResponseMessage>> AuthConfig { get; set; } = () => Task.FromResult(Config(name));
        public ConcurrentQueue<string> Tokens { get; } = [];

        public static HttpResponseMessage Config(string name) => Json(new AuthConfigResponse
        {
            ClientId = "client-" + name, Authority = "https://login.example/" + name, Scope = "api://" + name + "/access",
        });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == CloudRoutes.AuthConfig) return await AuthConfig();
            Tokens.Enqueue(request.Headers.Authorization!.ToString());
            var organizations = new List<OrganizationSummary> { new() { OrganizationId = Guid.NewGuid(), Name = name } };
            return path == CloudRoutes.AdminMe
                ? Json(new AdminMeResponse { UserPrincipalName = "admin@" + name, TenantId = "tenant-" + name, Organizations = organizations })
                : Json(organizations);
        }

        private static HttpResponseMessage Json<T>(T value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value, options: CloudJson.Options) };
    }
}
