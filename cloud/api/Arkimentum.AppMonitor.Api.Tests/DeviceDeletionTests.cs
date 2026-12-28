using System.Net;
using Arkimentum.AppMonitor.Api.Contracts;
using Arkimentum.AppMonitor.Api.Data;
using Arkimentum.AppMonitor.Api.Security;
using Arkimentum.AppMonitor.Api.Services;
using Azure;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Api.Tests;

/// <summary>What is left of a deleted device, what happens when the archive fails, and what a report under way leaves behind.</summary>
public sealed class DeviceDeletionTests : IDisposable
{
    private readonly TestHarness _harness = new();
    private Organization _organization = null!;
    private string _key = null!;

    [Fact]
    public async Task Everything_the_device_reported_is_gone_and_the_rest_names_nobody()
    {
        await SeedAsync();
        var device = await EnrollAsync("PC-1", "guid-1");
        var other = await EnrollAsync("PC-2", "guid-2");
        await ReportAsync(device);
        await ReportAsync(other);
        await _harness.Admin.CreateCommandAsync(TestHarness.CustomerAdmin, _organization.Id, device.DeviceId, new DeviceCommandRequest { Kind = DeviceCommandKind.ScanNow }, default);

        Assert.Equal(204, (await DeleteAsync(device)).Status);

        var row = await RowAsync(device);
        Assert.True(row.IsDeleted);
        Assert.Equal("guid-1", row.MachineGuid);
        Assert.Equal(Secrets.RevokedHash, row.DeviceKeyHash);
        Assert.Equal(string.Empty, row.DeviceName);
        Assert.Null(row.LastLogonUser);
        Assert.Null(row.EntraTenantId);
        Assert.Null(row.EntraDeviceId);
        Assert.Null(row.OsVersion);
        Assert.Null(row.AgentVersion);
        Assert.Null(row.LastSeenUtc);
        Assert.Null(row.LastScanUtc);
        Assert.Null(row.ConfigVersionApplied);
        Assert.Null(row.PrerequisitesJson);
        Assert.Equal(0, row.PendingUpdateCount + row.FailedUpdateCount);

        // The other device keeps all of its own.
        Assert.Equal([other.DeviceId], await _harness.Db.DeviceApps.Select(a => a.DeviceId).ToListAsync());
        Assert.Equal([other.DeviceId], await _harness.Db.DeviceUpdates.Select(a => a.DeviceId).ToListAsync());
        Assert.Equal([other.DeviceId], await _harness.Db.DeviceEvents.Select(a => a.DeviceId).ToListAsync());
        Assert.Empty(await _harness.Db.DeviceCommands.ToListAsync());
        Assert.Equal([other.DeviceId], _harness.Archive.Entries.Select(e => e.DeviceId));
        Assert.Equal("anna", (await RowAsync(other)).LastLogonUser);

        var audit = await _harness.Db.AuditLog.AsNoTracking().SingleAsync(a => a.Action == "device.deleted");
        Assert.Equal("PC-1", audit.Details);
        Assert.Equal(device.DeviceId.ToString(), audit.TargetId);
    }

    [Fact]
    public async Task A_deleted_machine_enrolls_again_under_the_same_id()
    {
        await SeedAsync();
        var device = await EnrollAsync("PC-1", "guid-1");
        await ReportAsync(device);
        await DeleteAsync(device);

        var again = await EnrollAsync("PC-1", "guid-1");
        Assert.Equal(device.DeviceId, again.DeviceId);
        await ReportAsync(again);
        var row = await RowAsync(again);
        Assert.False(row.IsDeleted);
        Assert.Equal("PC-1", row.DeviceName);
        Assert.Single(_harness.Archive.Entries);
    }

    [Fact]
    public async Task While_the_archive_cannot_be_emptied_the_device_stays_and_deleting_again_finishes()
    {
        await SeedAsync();
        var device = await EnrollAsync("PC-1", "guid-1");
        await ReportAsync(device);

        _harness.Archive.DeleteFailure = new RequestFailedException("storage is down");
        var failed = await DeleteAsync(device);
        Assert.Equal(503, failed.Status);
        Assert.Equal(ErrorCodes.DeletionIncomplete, failed.Error!.Code);
        Assert.False((await RowAsync(device)).IsDeleted);
        Assert.Equal(1, (await _harness.Admin.ListDevicesAsync(TestHarness.CustomerAdmin, _organization.Id, null, 1, 50, default)).Value!.Total);
        Assert.Equal(1, await _harness.Db.AuditLog.CountAsync(a => a.Action == "device.delete_incomplete"));
        Assert.Equal(0, await _harness.Db.AuditLog.CountAsync(a => a.Action == "device.deleted"));
        // It can add nothing meanwhile, not even with a report that was authenticated before.
        Assert.Equal(404, (await _harness.Devices.ReportAsync(device, Report(), "{}", default)).Status);

        _harness.Archive.DeleteFailure = null;
        Assert.Equal(204, (await DeleteAsync(device)).Status);
        Assert.Empty(_harness.Archive.Entries);
        Assert.True((await RowAsync(device)).IsDeleted);
    }

    [Fact]
    public async Task A_device_deleted_by_an_older_version_is_cleaned_by_deleting_it_again()
    {
        await SeedAsync();
        var device = await EnrollAsync("PC-1", "guid-1");
        await ReportAsync(device);
        await _harness.Db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.IsDeleted, true).SetProperty(d => d.DeviceKeyHash, new byte[32]));

        Assert.Equal(204, (await DeleteAsync(device)).Status);
        Assert.Empty(_harness.Archive.Entries);
        Assert.Empty(await _harness.Db.DeviceEvents.ToListAsync());
        Assert.Null((await RowAsync(device)).LastLogonUser);
    }

    [Fact]
    public async Task A_report_that_is_being_archived_while_the_device_is_deleted_leaves_nothing()
    {
        await SeedAsync();
        var device = await EnrollAsync("PC-1", "guid-1");
        _harness.Archive.BeforeArchive = async () => Assert.Equal(204, (await DeleteAsync(device)).Status);

        Assert.Equal(404, (await _harness.Devices.ReportAsync(device, Report(), "{}", default)).Status);
        Assert.Empty(_harness.Archive.Entries);
        Assert.Empty(await _harness.Db.DeviceEvents.ToListAsync());
    }

    [Fact]
    public async Task Nor_does_one_whose_machine_has_enrolled_again_by_then()
    {
        await SeedAsync();
        var device = await EnrollAsync("PC-1", "guid-1");
        _harness.Archive.BeforeArchive = async () =>
        {
            await DeleteAsync(device);
            await EnrollAsync("PC-1", "guid-1");
        };
        await _harness.Devices.ReportAsync(device, Report(), "{}", default);
        Assert.Empty(_harness.Archive.Entries);
    }

    [Fact]
    public async Task A_machine_that_enrolls_again_during_the_deletion_is_deleted_as_well()
    {
        await SeedAsync();
        var device = await EnrollAsync("PC-1", "guid-1");
        var times = 0;
        _harness.Archive.AfterDelete = async () =>
        {
            if (times++ > 0) return;
            await ReportAsync(await EnrollAsync("PC-1", "guid-1"));
        };

        Assert.Equal(204, (await DeleteAsync(device)).Status);
        Assert.Equal(2, times);
        Assert.Empty(_harness.Archive.Entries);
        Assert.Empty(await _harness.Db.DeviceEvents.ToListAsync());

        _harness.Archive.AfterDelete = () => EnrollAsync("PC-1", "guid-1");
        Assert.Equal(503, (await DeleteAsync(device)).Status);
        Assert.False((await RowAsync(device)).IsDeleted);
    }

    // ------------------------------------------------------------------------------------------------ the blob archive

    [Fact]
    public async Task Only_blobs_under_the_devices_own_prefix_are_listed_and_deleted()
    {
        var (organization, device) = (Guid.NewGuid(), Guid.NewGuid());
        var prefix = $"{organization:D}/{device:D}/";
        var storage = new FakeStorage([prefix + "2026/01/a.json", prefix + "2026/02/b.json"]);

        await storage.Archive.DeleteDeviceAsync(organization, device, default);

        Assert.Equal([prefix], storage.ListedPrefixes);
        Assert.Equal([prefix + "2026/01/a.json", prefix + "2026/02/b.json"], storage.Deleted.Order());
        Assert.StartsWith(prefix, BlobReportArchive.BlobName(organization, device, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task A_blob_that_cannot_be_deleted_is_a_failure_but_a_missing_container_is_not()
    {
        var (organization, device) = (Guid.NewGuid(), Guid.NewGuid());
        var refusing = new FakeStorage([$"{organization:D}/{device:D}/2026/01/a.json"]) { DeleteStatus = HttpStatusCode.Forbidden };
        await Assert.ThrowsAsync<RequestFailedException>(() => refusing.Archive.DeleteDeviceAsync(organization, device, default));
        await refusing.Archive.RemoveAsync(organization, device, DateTimeOffset.UtcNow, default); // never throws

        await new FakeStorage(null).Archive.DeleteDeviceAsync(organization, device, default);
    }

    // ------------------------------------------------------------------------------------------------ helpers

    private async Task SeedAsync() => (_organization, _key) = await _harness.SeedOrganizationAsync();

    private async Task<DeviceIdentity> EnrollAsync(string name, string machineGuid)
    {
        var enrolled = (await _harness.Devices.EnrollAsync(new EnrollRequest
        {
            OrganizationId = _organization.Id, EnrollmentKey = _key, DeviceName = name, MachineGuid = machineGuid,
            EntraTenantId = TestHarness.CustomerTenant, EntraDeviceId = "entra", OsVersion = "10.0.26300", AgentVersion = "1.1.60",
        }, "203.0.113.5", default)).Value!;
        return (await _harness.Authenticator.AuthenticateAsync($"Device {enrolled.DeviceId}:{enrolled.DeviceKey}", default))!;
    }

    private async Task ReportAsync(DeviceIdentity device) =>
        Assert.Equal(200, (await _harness.Devices.ReportAsync(device, Report(), "{}", default)).Status);

    private DeviceReport Report() => new()
    {
        ReportedUtc = _harness.Time.GetUtcNow(),
        AgentVersion = "1.1.60",
        LastLogonUser = "anna",
        LastScanUtc = _harness.Time.GetUtcNow(),
        ConfigVersionApplied = "1-x",
        Prerequisites = new PrerequisiteStatus { WingetAvailable = true },
        InstalledApps = [new ReportedApp { DisplayName = "7-Zip" }],
        Updates = [new ReportedUpdate { AppId = "git", State = UpdateState.Failed }],
        Events = [new ReportedEvent { OccurredUtc = _harness.Time.GetUtcNow(), Kind = ReportedEventKind.InstallFailed, AppId = "git", Message = "m" }],
    };

    private Task<ApiOutcome<object>> DeleteAsync(DeviceIdentity device) =>
        _harness.Admin.DeleteDeviceAsync(TestHarness.CustomerAdmin, _organization.Id, device.DeviceId, default);

    private Task<Device> RowAsync(DeviceIdentity device) => _harness.Db.Devices.AsNoTracking().SingleAsync(d => d.Id == device.DeviceId);

    public void Dispose() => _harness.Dispose();

    /// <summary>The two Blob Storage requests a deletion makes. No blobs at all (null) means the container does not exist.</summary>
    private sealed class FakeStorage : HttpMessageHandler
    {
        private readonly string[]? _blobs;

        public FakeStorage(string[]? blobs)
        {
            _blobs = blobs;
            var options = new BlobClientOptions { Transport = new HttpClientTransport(this) };
            options.Retry.MaxRetries = 0;
            Archive = new BlobReportArchive(new BlobContainerClient(new Uri("https://storage.example/reports"), options), NullLogger<BlobReportArchive>.Instance);
        }

        public BlobReportArchive Archive { get; }
        public List<string?> ListedPrefixes { get; } = [];
        public System.Collections.Concurrent.ConcurrentBag<string> Deleted { get; } = [];
        public HttpStatusCode DeleteStatus { get; init; } = HttpStatusCode.Accepted;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Delete)
            {
                if (DeleteStatus == HttpStatusCode.Accepted) Deleted.Add(Uri.UnescapeDataString(request.RequestUri!.AbsolutePath)["/reports/".Length..]);
                return Task.FromResult(new HttpResponseMessage(DeleteStatus));
            }
            if (_blobs is null)
            {
                var missing = new HttpResponseMessage(HttpStatusCode.NotFound);
                missing.Headers.Add("x-ms-error-code", "ContainerNotFound");
                return Task.FromResult(missing);
            }
            ListedPrefixes.Add(System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["prefix"]);
            var blobs = string.Concat(_blobs.Select(b => $"<Blob><Name>{b}</Name><Properties><Last-Modified>Thu, 01 Jan 2026 00:00:00 GMT</Last-Modified><Etag>0x1</Etag></Properties></Blob>"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"<?xml version=\"1.0\" encoding=\"utf-8\"?><EnumerationResults ServiceEndpoint=\"https://storage.example/\" ContainerName=\"reports\"><Blobs>{blobs}</Blobs><NextMarker /></EnumerationResults>",
                    System.Text.Encoding.UTF8, "application/xml"),
            });
        }
    }
}
