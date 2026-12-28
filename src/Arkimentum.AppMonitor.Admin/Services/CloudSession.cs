using System.Net.Http;
using System.Net;
using Arkimentum.AppMonitor.Admin.Infrastructure;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Networking;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Admin.Services;

/// <summary>
/// The console's single door to the AppMonitor cloud admin API: the server URL, the signed-in administrator, the
/// selected organization, and one typed method per endpoint.
///
/// <para>
/// Every call goes through <see cref="AdminAsync{T}"/>, which attaches a bearer token (refreshed silently when it
/// is about to expire) and logs the method, the absolute URL and the outcome at Information — so the console's log
/// answers "what did it ask the server, and what did the server say?" without a debugger.
/// </para>
///
/// <para>
/// Everything that belongs to one server - its sign-in configuration, the token, the administrator - lives in one
/// <see cref="ServerConnection"/>, and pointing the session at another server starts a new, empty one. An operation keeps
/// the connection it started with, so an answer that arrives late lands in the connection it was asked for, which nobody
/// reads any more, and a token can only travel to the server it was acquired for.
/// </para>
/// </summary>
public sealed class CloudSession : IDisposable
{
    /// <summary>Refresh a token this long before it actually expires, so a slow call cannot outlive it.</summary>
    private static readonly TimeSpan TokenSkew = TimeSpan.FromMinutes(5);

    private readonly ILogger<CloudSession> _log;
    private readonly ICloudClientFactory _clients;
    private readonly IAuthenticator _authenticator;
    private readonly ICloudSessionHost _host;

    private readonly List<CloudClient> _created = [];
    private volatile ServerConnection? _connection;

    public CloudSession(ILogger<CloudSession> log, ICloudClientFactory clients, IAuthenticator authenticator, ICloudSessionHost host)
    {
        _log = log;
        _clients = clients;
        _authenticator = authenticator;
        _host = host;
    }

    /// <summary>
    /// Raised whenever the connection state, the account or the selected organization changes. Always raised on
    /// the UI thread: the view models answer it by refilling bound collections, which WPF only allows there, and
    /// the async methods below complete on thread-pool threads.
    /// </summary>
    public event Action? Changed;

    private void RaiseChanged() => _host.OnUiThread(() => Changed?.Invoke());

    public string? ServerUrl => _connection?.Url;

    /// <summary>The sign-in configuration of <see cref="ServerUrl"/>; null until that server has given it.</summary>
    public AuthConfigResponse? AuthConfig => _connection?.AuthConfig;

    public AdminMeResponse? Me => _connection?.Me;

    public OrganizationSummary? Organization => _connection?.Organization;

    public bool IsSignedIn => _connection is { Me: not null, Token: not null };

    public string? SignedInAccount => Me?.UserPrincipalName ?? _authenticator.SignedInAccount;

    public string? SignedInDisplayName => Me?.DisplayName;

    public Guid? OrganizationId => Organization?.OrganizationId;

    public string OrganizationName => Organization?.Name ?? string.Empty;

    // ---------------------------------------------------------------- connect / sign in / sign out

    /// <summary>
    /// True when <see cref="ConnectAsync"/> with this URL would leave the server the session is on, and with it the
    /// organization - from the moment it is called, also when the new server never answers.
    /// </summary>
    public bool LeavesServer(string serverUrl) =>
        _connection is { } connection && !string.Equals(Normalise(serverUrl), connection.Url, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <see cref="SelectOrganization"/> with this organization would leave the one selected now.</summary>
    public bool LeavesOrganization(Guid organizationId) => OrganizationId is { } current && current != organizationId;

    /// <summary>
    /// Points the session at a server and reads its unauthenticated sign-in configuration. When the URL changes, nothing of
    /// the previous server is kept - not its sign-in configuration either, also when the new one does not answer - so a token
    /// for one deployment can never leak into another. Throws <see cref="OperationCanceledException"/> when the session was
    /// pointed at yet another server before the answer came.
    /// </summary>
    public async Task<AuthConfigResponse> ConnectAsync(string serverUrl, CancellationToken ct)
    {
        var normalised = Normalise(serverUrl);
        if (_connection is not { } connection || LeavesServer(serverUrl))
        {
            var switched = _connection is not null;
            _connection = connection = new ServerConnection(normalised);
            // The pages drop what they show of the previous server now, not when the new one has answered.
            if (switched) RaiseChanged();
        }

        var client = Client(connection);
        var url = connection.Absolute(CloudRoutes.AuthConfig);
        _log.LogInformation("Cloud GET {Url}", url);
        try
        {
            var config = await client.GetAuthConfigAsync(ct).ConfigureAwait(false);
            _log.LogInformation("Cloud GET {Url} -> 200; clientId={ClientId} authority={Authority} scope={Scope}",
                url, config.ClientId, config.Authority, config.Scope);
            connection.AuthConfig = config;
            ThrowIfLeft(connection);
            _host.RememberServer(normalised);
            RaiseChanged();
            return config;
        }
        catch (CloudException ex)
        {
            _log.LogInformation("Cloud GET {Url} -> {Status} {Code}", url, (int?)ex.Status ?? 0, ex.Code);
            throw;
        }
    }

    /// <summary>
    /// Acquires a token (silently when the cache still has one) and reads <c>/admin/me</c>. When the administrator
    /// administers exactly one organization it is selected straight away, which is the common case.
    /// </summary>
    public async Task<AdminMeResponse> SignInAsync(bool allowInteractive, CancellationToken ct)
    {
        if (_connection is not { AuthConfig: { } config } connection)
            throw new InvalidOperationException("Connect to a server before signing in.");
        connection.Token = await _authenticator.AcquireTokenAsync(config, allowInteractive, ct).ConfigureAwait(false);
        ThrowIfLeft(connection);

        var me = await AdminAsync<AdminMeResponse>(connection, HttpMethod.Get, CloudRoutes.AdminMe, null, null, ct).ConfigureAwait(false);
        connection.Me = me;
        ThrowIfLeft(connection);
        _log.LogInformation("Signed in as {User} ({Tenant}); {Count} organization(s).",
            me.UserPrincipalName, me.TenantId, me.Organizations.Count);

        // The only organization is chosen by itself, except over another one: another account signed in, and what is being
        // edited for the first one would be gone without a question. The Connect page asks.
        if (me.Organizations is [var only] && !LeavesOrganization(only.OrganizationId)) SelectOrganization(only);
        else RaiseChanged();
        return me;
    }

    public void SelectOrganization(OrganizationSummary? organization)
    {
        if (_connection is not { } connection || ReferenceEquals(connection.Organization, organization)) return;
        connection.Organization = organization;
        if (organization is not null)
            _log.LogInformation("Organization selected: {Name} ({Id}).", organization.Name, organization.OrganizationId);
        RaiseChanged();
    }

    public async Task SignOutAsync(CancellationToken ct)
    {
        var connection = _connection;
        _log.LogInformation("Signing out of {Url}.", connection?.Url);
        await _authenticator.SignOutAsync(connection?.AuthConfig, ct).ConfigureAwait(false);
        // A new connection rather than an emptied one: a token refresh still under way must not sign in again. The server
        // and its sign-in configuration stay. Nothing to do when the session has moved to another server meanwhile.
        if (connection is not null && ReferenceEquals(_connection, connection))
            _connection = new ServerConnection(connection.Url) { AuthConfig = connection.AuthConfig, Client = connection.Client };
        RaiseChanged();
    }

    /// <summary>Ends an operation whose server is no longer the session's: its answer concerns nobody.</summary>
    private void ThrowIfLeft(ServerConnection connection)
    {
        if (ReferenceEquals(_connection, connection)) return;
        _log.LogInformation("Ignoring a late answer from {Url}; the console is no longer connected to it.", connection.Url);
        throw new OperationCanceledException();
    }

    // ---------------------------------------------------------------- the one call everything goes through

    public Task<T> AdminAsync<T>(HttpMethod method, string relativePath, object? body = null,
        string? ifMatch = null, CancellationToken ct = default) =>
        AdminAsync<T>(_connection ?? throw new InvalidOperationException("Connect to a server before calling the admin API."),
            method, relativePath, body, ifMatch, ct);

    /// <summary>Client, token and URL all come from the same connection, whatever the session points at by then.</summary>
    private async Task<T> AdminAsync<T>(ServerConnection connection, HttpMethod method, string relativePath, object? body,
        string? ifMatch, CancellationToken ct)
    {
        var client = Client(connection);
        var token = await TokenAsync(connection, ct).ConfigureAwait(false);
        var url = connection.Absolute(relativePath);
        _log.LogInformation("Cloud {Method} {Url}", method.Method, url);
        try
        {
            var result = await client.AdminAsync<T>(method, relativePath, token, body, ct, ifMatch).ConfigureAwait(false);
            _log.LogInformation("Cloud {Method} {Url} -> 200", method.Method, url);
            return result;
        }
        catch (CloudException ex)
        {
            _log.LogInformation("Cloud {Method} {Url} -> {Status} {Code}: {Message}",
                method.Method, url, (int?)ex.Status ?? 0, ex.Code ?? "-", ex.Message);
            throw;
        }
    }

    // ---------------------------------------------------------------- typed endpoints

    private string OrganizationRoute(string suffix = "") =>
        OrganizationRoute(OrganizationId ?? throw new InvalidOperationException("No organization is selected."), suffix);

    private static string OrganizationRoute(Guid organizationId, string suffix) =>
        $"{CloudRoutes.AdminOrganizations}/{organizationId}{suffix}";

    public Task<List<OrganizationSummary>> GetOrganizationsAsync(CancellationToken ct) =>
        AdminAsync<List<OrganizationSummary>>(HttpMethod.Get, CloudRoutes.AdminOrganizations, ct: ct);

    /// <summary>
    /// Creates an organization. Global administrators only — the console only offers it when
    /// <see cref="AdminMeResponse.IsGlobalAdmin"/> is set, and the server enforces it again. The response carries
    /// the enrollment key, which is the only time it is ever returned.
    /// </summary>
    public Task<CreateOrganizationResponse> CreateOrganizationAsync(string name, string? entraTenantId, CancellationToken ct) =>
        AdminAsync<CreateOrganizationResponse>(HttpMethod.Post, CloudRoutes.AdminOrganizations,
            new CreateOrganizationRequest { Name = name, EntraTenantId = string.IsNullOrWhiteSpace(entraTenantId) ? null : entraTenantId.Trim() },
            ct: ct);

    public Task<PagedResult<DeviceSummary>> GetDevicesAsync(string? search, int page, int pageSize, CancellationToken ct) =>
        AdminAsync<PagedResult<DeviceSummary>>(HttpMethod.Get,
            OrganizationRoute($"/devices?search={Uri.EscapeDataString(search ?? string.Empty)}&page={page}&pageSize={pageSize}"), ct: ct);

    public Task<DeviceDetail> GetDeviceAsync(Guid deviceId, CancellationToken ct) =>
        AdminAsync<DeviceDetail>(HttpMethod.Get, OrganizationRoute($"/devices/{deviceId}"), ct: ct);

    /// <summary>The endpoint answers 204, so there is nothing to return; a failure throws.</summary>
    public async Task DeleteDeviceAsync(Guid deviceId, CancellationToken ct) =>
        await AdminAsync<string>(HttpMethod.Delete, OrganizationRoute($"/devices/{deviceId}"), ct: ct).ConfigureAwait(false);

    public Task<DeviceCommand> SendCommandAsync(Guid deviceId, DeviceCommandKind kind, string? argument, CancellationToken ct) =>
        AdminAsync<DeviceCommand>(HttpMethod.Post, OrganizationRoute($"/devices/{deviceId}/commands"),
            new DeviceCommandRequest { Kind = kind, Argument = argument }, ct: ct);

    public Task<List<OrganizationInventoryItem>> GetInventoryAsync(string? search, bool onlyUnmonitored, CancellationToken ct) =>
        AdminAsync<List<OrganizationInventoryItem>>(HttpMethod.Get,
            OrganizationRoute($"/inventory?search={Uri.EscapeDataString(search ?? string.Empty)}&onlyUnmonitored={(onlyUnmonitored ? "true" : "false")}"), ct: ct);

    // The configuration endpoints name their organization: a load or a publish can outlast a switch to another one, and
    // must go to the organization its document belongs to, not to whichever is selected by then.
    public Task<OrganizationConfigResponse> GetConfigAsync(Guid organizationId, CancellationToken ct) =>
        AdminAsync<OrganizationConfigResponse>(HttpMethod.Get, OrganizationRoute(organizationId, "/config"), ct: ct);

    public Task<OrganizationConfigResponse> PutConfigAsync(Guid organizationId, SettingsDocument settings, string? baseConfigVersion, string? comment, CancellationToken ct) =>
        AdminAsync<OrganizationConfigResponse>(HttpMethod.Put, OrganizationRoute(organizationId, "/config"),
            new OrganizationConfigUpdateRequest { BaseConfigVersion = baseConfigVersion, Settings = settings, Comment = comment },
            ifMatch: baseConfigVersion, ct: ct);

    /// <summary>Who changed the configuration, when and why. The entries carry the version, not the document.</summary>
    public Task<PagedResult<ConfigHistoryEntry>> GetConfigHistoryAsync(Guid organizationId, int page, int pageSize, CancellationToken ct) =>
        AdminAsync<PagedResult<ConfigHistoryEntry>>(HttpMethod.Get,
            OrganizationRoute(organizationId, $"/config/history?page={page}&pageSize={pageSize}"), ct: ct);

    /// <summary>
    /// The settings exactly as they were at one revision. The response deliberately carries no ETag: restoring is
    /// a normal PUT of these settings against the <em>current</em> version, which appends a revision rather than
    /// rewinding the history — sending the historical version as If-Match would always 409.
    /// </summary>
    public Task<OrganizationConfigResponse> GetConfigRevisionAsync(Guid organizationId, long historyId, CancellationToken ct) =>
        AdminAsync<OrganizationConfigResponse>(HttpMethod.Get, OrganizationRoute(organizationId, $"/config/history/{historyId}"), ct: ct);

    /// <summary>The organization-wide event feed. Newest first; <paramref name="since"/> is optional.</summary>
    public Task<PagedResult<OrganizationEvent>> GetEventsAsync(DateTimeOffset? since, int page, int pageSize, CancellationToken ct) =>
        AdminAsync<PagedResult<OrganizationEvent>>(HttpMethod.Get,
            OrganizationRoute($"/events?{(since is { } s ? "since=" + Uri.EscapeDataString(s.ToString("O")) + "&" : "")}page={page}&pageSize={pageSize}"), ct: ct);

    public Task<EnrollmentInfoResponse> GetEnrollmentAsync(CancellationToken ct) =>
        AdminAsync<EnrollmentInfoResponse>(HttpMethod.Get, OrganizationRoute("/enrollment"), ct: ct);

    public Task<EnrollmentInfoResponse> RotateEnrollmentKeyAsync(CancellationToken ct) =>
        AdminAsync<EnrollmentInfoResponse>(HttpMethod.Post, OrganizationRoute("/enrollment/rotate"), ct: ct);

    // ---------------------------------------------------------------- helpers

    /// <summary>The message an <see cref="ApiError"/> (or any other failure) should show inline on a page.</summary>
    public static string Describe(Exception exception) => exception switch
    {
        CloudException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } ex =>
            Resources.Strings.CloudNotAuthorised(ex.Message),
        CloudException ex => ex.Message,
        AuthenticationRequiredException ex => ex.Message,
        OperationCanceledException => Resources.Strings.CloudCancelled,
        TimeoutException ex => ex.Message,
        HttpRequestException ex => Resources.Strings.CloudUnreachable(ex.Message),
        _ => $"{exception.GetType().Name}: {exception.Message}",
    };

    private async Task<string> TokenAsync(ServerConnection connection, CancellationToken ct)
    {
        var config = connection.AuthConfig ?? throw new InvalidOperationException("Connect to a server before calling the admin API.");
        if (connection.Token is { } token && token.ExpiresOn - TokenSkew > DateTimeOffset.UtcNow) return token.AccessToken;
        var fresh = await _authenticator.AcquireTokenAsync(config, allowInteractive: false, ct).ConfigureAwait(false);
        connection.Token = fresh;
        return fresh.AccessToken;
    }

    private CloudClient Client(ServerConnection connection)
    {
        if (connection.Client is { } existing) return existing;

        // The client of a previous connection may still have a request in flight (the log showed "The
        // CancellationTokenSource has been disposed" from exactly that): all of them are disposed with the session.
        var proxy = _host.ProxyUrl;
        var client = _clients.Create(connection.Url, string.IsNullOrWhiteSpace(proxy) ? null : proxy);
        _created.Add(client);
        connection.Client = client;
        _log.LogInformation("Cloud client created for {Url}{Proxy}.", connection.Url,
            string.IsNullOrWhiteSpace(proxy) ? string.Empty : $" through proxy {ProxyAddress.Describe(proxy)}");
        return client;
    }

    /// <summary>Trailing slashes off, and a bare host gets https:// so "appmonitor.example.com" just works.</summary>
    public static string Normalise(string serverUrl)
    {
        var text = (serverUrl ?? string.Empty).Trim().TrimEnd('/');
        if (text.Length == 0) return text;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        return text;
    }

    public void Dispose()
    {
        foreach (var client in _created) client.Dispose();
        _created.Clear();
        _connection = null;
    }

    /// <summary>What the session knows about, and holds for, one server.</summary>
    private sealed class ServerConnection(string url)
    {
        public string Url { get; } = url;
        public CloudClient? Client { get; set; }
        public AuthConfigResponse? AuthConfig { get; set; }
        public AuthToken? Token { get; set; }
        public AdminMeResponse? Me { get; set; }
        public OrganizationSummary? Organization { get; set; }

        public string Absolute(string relativePath) => Url.TrimEnd('/') + relativePath;
    }
}
