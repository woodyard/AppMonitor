using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Inventory;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Prerequisites;
using Arkimentum.AppMonitor.Service;
using Arkimentum.AppMonitor.Service.Cloud;
using Arkimentum.AppMonitor.Service.State;
using Arkimentum.AppMonitor.Service.Update;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>The cloud sync service against a small local server: when it enrolls again, and what it does when that is refused.</summary>
public sealed class CloudReenrollmentTests : IDisposable
{
    private readonly string _rootPath = @"SOFTWARE\Arkimentum.AppMonitor.Tests\" + Guid.NewGuid().ToString("N");
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "appmonitor-cloud-" + Guid.NewGuid().ToString("N"));
    private readonly RegistryKey _hive;
    private readonly Server _server = new();
    private readonly DeviceCredentialStore _store;
    private readonly DeviceCredential _credential;

    public CloudReenrollmentTests()
    {
        _hive = Registry.CurrentUser.CreateSubKey(_rootPath, writable: true)!;
        _credential = new DeviceCredential { OrganizationId = Guid.NewGuid(), DeviceId = Guid.NewGuid(), DeviceKey = "stored", ServerUrl = _server.Url };
        using (var key = _hive.CreateSubKey(AgentSettings.RegistryRoot))
        {
            key.SetValue("CloudServerUrl", _server.Url);
            key.SetValue("CloudOrganizationId", _credential.OrganizationId.ToString());
            key.SetValue("CloudEnrollmentKey", "enrollment-key");
            key.SetValue("WingetEnabled", 0, RegistryValueKind.DWord);
            key.SetValue("UseCatalog", 0, RegistryValueKind.DWord);
        }
        _store = new DeviceCredentialStore(NullLogger<DeviceCredentialStore>.Instance, _folder);
        _store.Save(_credential);
    }

    public void Dispose()
    {
        _server.Dispose();
        _hive.Dispose();
        try { Registry.CurrentUser.DeleteSubKeyTree(_rootPath, false); } catch { }
        try { Directory.Delete(_folder, true); } catch { }
    }

    [Fact]
    public async Task A_refused_enrollment_goes_back_to_the_stored_credential()
    {
        var (service, _) = Create();
        _server.Report = (401, """{"code":"unauthorized","message":"no"}""");
        _server.Enroll = (401, """{"code":"invalid_enrollment_key","message":"no"}""");
        Assert.False(await service.ReportNowAsync(default));   // turned down
        Assert.False(await service.ReportNowAsync(default));   // enrolls again, refused

        _server.Report = Server.Accepted;                      // the organization is active again
        Assert.True(await service.ReportNowAsync(default));

        Assert.Equal(["report", "enroll", "report"], _server.Calls);
        Assert.Equal("stored", _store.Load()!.DeviceKey);
    }

    [Fact]
    public async Task Without_an_enrollment_key_the_stored_credential_is_tried_again()
    {
        using (var key = _hive.CreateSubKey(AgentSettings.RegistryRoot)) key.SetValue("CloudEnrollmentKey", "");
        var (service, _) = Create();
        _server.Report = (401, """{"code":"unauthorized","message":"no"}""");
        Assert.False(await service.ReportNowAsync(default));
        Assert.False(await service.ReportNowAsync(default));
        _server.Report = Server.Accepted;
        Assert.True(await service.ReportNowAsync(default));
        Assert.Equal(["report", "report"], _server.Calls);
    }

    [Fact]
    public async Task An_answer_from_something_in_between_does_not_enroll_again()
    {
        var (service, _) = Create();
        foreach (var answer in new[] { (403, "<html>stopped</html>"), (401, "<html>sign in</html>"), (503, "") })
        {
            _server.Report = answer;
            Assert.False(await service.ReportNowAsync(default));
        }
        _server.Report = Server.Accepted;
        Assert.True(await service.ReportNowAsync(default));
        Assert.DoesNotContain("enroll", _server.Calls);
    }

    [Fact]
    public async Task A_rejected_credential_is_replaced_by_enrolling()
    {
        var (service, _) = Create();
        _server.Report = (401, """{"code":"unauthorized","message":"no"}""");
        Assert.False(await service.ReportNowAsync(default));
        _server.Report = Server.Accepted;
        _server.Enroll = (200, JsonSerializer.Serialize(new EnrollResponse { DeviceId = _credential.DeviceId, DeviceKey = "new", OrganizationName = "Contoso" }, CloudJson.Options));
        Assert.True(await service.ReportNowAsync(default));
        Assert.Equal(["report", "enroll", "report"], _server.Calls);
        Assert.Equal("new", _store.Load()!.DeviceKey);
    }

    [Fact]
    public async Task A_command_is_carried_out_once_and_acknowledged_after_a_restart()
    {
        var command = Guid.NewGuid();
        _server.Config = (200, JsonSerializer.Serialize(new DeviceConfigResponse
        {
            OrganizationId = _credential.OrganizationId,
            OrganizationName = "Contoso",
            ConfigVersion = "1-aaaaaaaa",
            Settings = new SettingsDocument(),
            Commands = [new DeviceCommand { CommandId = command, Kind = DeviceCommandKind.ScanNow }],
        }, CloudJson.Options));

        var (_, before) = Create();
        await before.ConfigRefresh!(default);
        Assert.True(before.ScanRequested);

        var (second, after) = Create();   // the service was restarted before a report went out
        await after.ConfigRefresh!(default);
        Assert.False(after.ScanRequested);
        Assert.True(await second.ReportNowAsync(default));
        Assert.Equal([command], JsonSerializer.Deserialize<DeviceReport>(_server.LastReport!, CloudJson.Options)!.AcknowledgedCommands);
    }

    /// <summary>"Update agent" while the device cannot: the console keeps it as pending until it has been carried out.</summary>
    [Fact]
    public async Task An_update_command_is_acknowledged_only_when_it_has_ended_and_never_carried_out_twice()
    {
        DeviceCommand first = new() { CommandId = Guid.NewGuid(), Kind = DeviceCommandKind.UpdateAgent, Argument = "98.0.0" },
            latest = new() { CommandId = Guid.NewGuid(), Kind = DeviceCommandKind.UpdateAgent, Argument = "99.0.0", IssuedBy = "admin@contoso.test" };
        _server.Config = (200, JsonSerializer.Serialize(new DeviceConfigResponse
        {
            OrganizationId = _credential.OrganizationId, OrganizationName = "Contoso", ConfigVersion = "1-aaaaaaaa", Settings = new SettingsDocument(), Commands = [first, latest],
        }, CloudJson.Options));
        var marker = Path.Combine(_folder, "update-pending.json");   // another agent update is under way
        await File.WriteAllTextAsync(marker, $$"""{"fromVersion":"{{UpdateCoordinator.ServiceVersion}}","toVersion":"98.0.0","startedUtc":"{{DateTimeOffset.UtcNow:O}}"}""");
        var feed = new Feed();
        async Task<DeviceReport> RunAndReportAsync(CloudSyncService service, UpdateCoordinator coordinator)
        {
            await coordinator.ConfigRefresh!(default);   // the server sends both on every poll until they are acknowledged
            await service.RunWaitingUpdateCommandAsync(default);
            Assert.True(await service.ReportNowAsync(default));
            return JsonSerializer.Deserialize<DeviceReport>(_server.LastReport!, CloudJson.Options)!;
        }

        var (before, coordinator) = Create(feed);
        Assert.Equal([first.CommandId], (await RunAndReportAsync(before, coordinator)).AcknowledgedCommands.Distinct());   // replaced by the latest

        File.Delete(marker);
        var (after, restarted) = Create(feed);
        Assert.Contains(latest.CommandId, (await RunAndReportAsync(after, restarted)).AcknowledgedCommands);
        Assert.Contains(latest.CommandId, (await RunAndReportAsync(after, restarted)).AcknowledgedCommands);   // sent once more: acknowledged again
        Assert.Equal(2, feed.Asked);   // kept out once, carried out once
    }

    /// <summary>The release mirror is asked with the loop's credential, and a refused one is replaced as after a refused report.</summary>
    [Fact]
    public async Task The_release_mirror_answers_an_enrolled_device_and_a_refused_credential_is_replaced()
    {
        var (_, coordinator) = Create();
        var mirror = ((AgentUpdater)coordinator.SelfUpdater!).CloudManifestResolver!;
        _server.Config = (200, """{"version":"99.0.0","channel":"stable","packageUrl":"https://example.invalid/agent.zip","sha256":"x"}""");
        Assert.Equal("99.0.0", (await mirror("stable", default))!.Version);

        _server.Config = (404, """{"code":"not_found","message":"No release manifest is published."}""");
        Assert.Null(await mirror("stable", default));

        _server.Config = (401, """{"code":"unauthorized","message":"no"}""");
        await Assert.ThrowsAsync<CloudException>(() => mirror("stable", default));
        _server.Config = (404, "{}");
        _server.Enroll = (200, JsonSerializer.Serialize(new EnrollResponse { DeviceId = _credential.DeviceId, DeviceKey = "new", OrganizationName = "Contoso" }, CloudJson.Options));
        Assert.Null(await mirror("stable", default));
        Assert.Equal(["release", "release", "release", "enroll", "release"], _server.Calls);
    }

    [Fact]
    public async Task While_enrolling_is_put_off_the_release_mirror_does_not_enroll_either()
    {
        File.Delete(Path.Combine(_folder, "device.credential"));
        var (_, coordinator) = Create();
        var mirror = ((AgentUpdater)coordinator.SelfUpdater!).CloudManifestResolver!;
        for (var i = 0; i < 3; i++) await Assert.ThrowsAsync<CloudException>(() => mirror("stable", default));
        Assert.Equal(["enroll"], _server.Calls);
    }

    /// <summary>A release feed that offers 99.0.0, whose package cannot be downloaded.</summary>
    private sealed class Feed : HttpMessageHandler
    {
        public int Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var manifest = request.RequestUri!.AbsolutePath.EndsWith("manifest.json", StringComparison.Ordinal);
            if (manifest) Asked++;
            return Task.FromResult(new HttpResponseMessage(manifest ? HttpStatusCode.OK : HttpStatusCode.NotFound)
            {
                RequestMessage = request,
                Content = new StringContent(manifest ? $$"""{"version":"99.0.0","channel":"stable","packageUrl":"https://example.invalid/agent.zip","sha256":"{{new string('a', 64)}}"}""" : ""),
            });
        }

        protected override void Dispose(bool disposing) { }
    }

    private (CloudSyncService Service, UpdateCoordinator Coordinator) Create(HttpMessageHandler? feed = null)
    {
        var logs = NullLoggerFactory.Instance;
        var cache = new CloudConfigCache(NullLogger<CloudConfigCache>.Instance, _folder);
        var settings = new SettingsProvider(new RegistryConfigurationReader(NullLogger<RegistryConfigurationReader>.Instance, null, _hive, () => cache.CurrentSettings()),
            NullLogger<SettingsProvider>.Instance) { Overrides = s => s with { StateDirectory = _folder, LogDirectory = _folder } };
        settings.Reload();
        var pipe = new PipeServer(NullLogger<PipeServer>.Instance, "appmonitor-test-" + Guid.NewGuid().ToString("N"));   // never started
        var scanner = new InstalledAppScanner(NullLogger<InstalledAppScanner>.Instance);
        var coordinator = new UpdateCoordinator(NullLogger<UpdateCoordinator>.Instance, logs, settings, new StateStore(NullLogger<StateStore>.Instance), pipe, scanner,
            new TrayLauncher(NullLogger<TrayLauncher>.Instance, pipe), new PrerequisiteManager(NullLogger<PrerequisiteManager>.Instance));
        var updater = new AgentUpdater(NullLogger<AgentUpdater>.Instance, logs, settings, coordinator, new AgentUpdaterOptions { StateDirectory = _folder, DryRun = true, Handler = feed });
        var service = new CloudSyncService(NullLogger<CloudSyncService>.Instance, logs, settings, coordinator, cache, _store, scanner,
            new JsonCatalogProvider(NullLogger<JsonCatalogProvider>.Instance), updater, new CloudSyncOptions { StateDirectory = _folder, DryRun = true });
        return (service, coordinator);
    }

    private sealed class Server : IDisposable
    {
        public static readonly (int, string) Accepted = (200, """{"accepted":true,"configChanged":false}""");

        private readonly HttpListener _listener = new();

        public Server()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://localhost:{port}";
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string Url { get; }
        public List<string> Calls { get; } = [];
        public (int Status, string Body) Report { get; set; } = Accepted;
        public (int Status, string Body) Enroll { get; set; } = (500, "");
        public (int Status, string Body) Config { get; set; } = (500, "");
        public string? LastReport { get; private set; }

        private async Task LoopAsync()
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync();
                    var call = context.Request.Url!.Segments[^1];
                    using (var reader = new StreamReader(context.Request.InputStream))
                    {
                        var body = await reader.ReadToEndAsync();
                        if (call == "report") LastReport = body;
                    }
                    Calls.Add(call);
                    var (status, text) = call switch { "report" => Report, "enroll" => Enroll, _ => Config };
                    var bytes = Encoding.UTF8.GetBytes(text);
                    context.Response.StatusCode = status;
                    context.Response.ContentType = text.StartsWith('{') ? "application/json" : "text/html";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        }

        public void Dispose() => _listener.Close();
    }
}
