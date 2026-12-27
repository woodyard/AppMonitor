using Arkimentum.AppMonitor.Api.Contracts;
using Arkimentum.AppMonitor.Api.Data;
using Arkimentum.AppMonitor.Api.Security;
using Arkimentum.AppMonitor.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Api.Tests;

/// <summary>
/// A report is stored in one transaction, and the execution strategy may run it again. SQLite cannot show two reports
/// waiting for each other the way Azure SQL does (it locks the whole database); what these tests pin is that a failure
/// half-way changes nothing and that a second run adds nothing twice.
/// </summary>
public sealed class ReportTransactionTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly FailAfterSave _failure = new();
    private readonly AppMonitorDbContext _db;
    private readonly RecordingReportArchive _archive = new();
    private readonly DeviceService _devices;
    private DeviceIdentity _identity = null!;

    public ReportTransactionTests()
    {
        _connection = new SqliteConnection("Filename=:memory:");
        _connection.Open();
        _db = new AppMonitorDbContext(new DbContextOptionsBuilder<AppMonitorDbContext>()
            .UseSqlite(_connection, o => o.ExecutionStrategy(d => new RetryOnTestFailure(d)))
            .AddInterceptors(_failure)
            .Options);
        _db.Database.EnsureCreated();
        var options = new ServerOptions();
        _devices = new DeviceService(_db, options, new EnrollRateLimiter(options), _archive, NullLogger<DeviceService>.Instance);
    }

    [Fact]
    public async Task A_report_that_fails_before_the_commit_leaves_the_previous_snapshot()
    {
        await SeedAsync();
        await _devices.ReportAsync(_identity, Report("First", "one"), "{}", default);

        _failure.Failures = int.MaxValue;
        await Assert.ThrowsAnyAsync<Exception>(() => _devices.ReportAsync(_identity, Report("Second", "two"), "{}", default));
        _failure.Failures = 0;

        Assert.Equal("First", (await _db.DeviceApps.AsNoTracking().SingleAsync()).DisplayName);
        Assert.Equal("First", (await _db.DeviceUpdates.AsNoTracking().SingleAsync()).AppId);
        Assert.Equal("one", (await _db.DeviceEvents.AsNoTracking().SingleAsync()).Message);
        Assert.Single(_archive.Entries);
    }

    [Fact]
    public async Task A_retried_report_is_stored_once()
    {
        await SeedAsync();
        _failure.Failures = 2;

        var outcome = await _devices.ReportAsync(_identity, Report("App", "one"), "{}", default);

        Assert.Equal(200, outcome.Status);
        Assert.Equal(0, _failure.Failures);
        Assert.Equal(1, await _db.DeviceApps.CountAsync());
        Assert.Equal(1, await _db.DeviceUpdates.CountAsync());
        Assert.Equal(1, await _db.DeviceEvents.CountAsync());
        Assert.Single(_archive.Entries);
    }

    [Fact]
    public async Task A_report_for_a_device_that_is_gone_is_not_found()
    {
        await SeedAsync();
        var outcome = await _devices.ReportAsync(_identity with { DeviceId = Guid.NewGuid() }, Report("App", "one"), "{}", default);
        Assert.Equal(404, outcome.Status);
        Assert.Equal(0, await _db.DeviceApps.CountAsync());
        Assert.Empty(_archive.Entries);
    }

    [Fact]
    public async Task A_retried_deletion_erases_once_and_a_failed_one_erases_nothing()
    {
        await SeedAsync();
        await _devices.ReportAsync(_identity, Report("App", "one"), "{}", default);
        var admin = new AdminService(_db, new ServerOptions { OperatorTenantId = TestHarness.OperatorTenant }, _archive, NullLogger<AdminService>.Instance);

        _failure.Failures = int.MaxValue;
        await Assert.ThrowsAnyAsync<Exception>(() => admin.DeleteDeviceAsync(TestHarness.GlobalAdmin, _identity.OrganizationId, _identity.DeviceId, default));
        Assert.False((await _db.Devices.AsNoTracking().SingleAsync()).IsDeleted);
        Assert.Equal(1, await _db.DeviceEvents.CountAsync());

        _failure.Failures = 2;
        Assert.Equal(204, (await admin.DeleteDeviceAsync(TestHarness.GlobalAdmin, _identity.OrganizationId, _identity.DeviceId, default)).Status);
        Assert.True((await _db.Devices.AsNoTracking().SingleAsync()).IsDeleted);
        Assert.Equal(0, await _db.DeviceEvents.CountAsync());
        Assert.Equal(1, await _db.AuditLog.CountAsync(a => a.Action == "device.deleted"));
    }

    [Fact]
    public async Task A_retried_publish_writes_one_version_and_one_history_row()
    {
        await SeedAsync();
        var admin = new AdminService(_db, new ServerOptions { OperatorTenantId = TestHarness.OperatorTenant }, _archive, NullLogger<AdminService>.Instance);
        _failure.Failures = 2;
        var settings = new SettingsDocument();
        settings.Global["ScanIntervalMinutes"] = SettingValue.From(120);

        var outcome = await admin.PutConfigAsync(TestHarness.GlobalAdmin, _identity.OrganizationId, new OrganizationConfigUpdateRequest { Settings = settings }, null, default);

        Assert.Equal(200, outcome.Status);
        Assert.Equal(1, await _db.OrganizationConfigHistory.CountAsync());
        Assert.Equal(1, await _db.AuditLog.CountAsync(a => a.Action == "config.updated"));
    }

    private async Task SeedAsync()
    {
        var organization = new Organization { Id = Guid.NewGuid(), Name = "Contoso", EnrollmentKeyHash = new byte[32], IsActive = true };
        var device = new Device { Id = Guid.NewGuid(), OrganizationId = organization.Id, MachineGuid = "guid", DeviceName = "PC", DeviceKeyHash = Secrets.Hash("key") };
        _db.AddRange(organization, device);
        await _db.SaveChangesAsync();
        _identity = new DeviceIdentity(device.Id, organization.Id, organization.Name, device.DeviceName);
    }

    private static DeviceReport Report(string app, string message) => new()
    {
        ReportedUtc = DateTimeOffset.UtcNow,
        AgentVersion = "1.1.59",
        InstalledApps = [new ReportedApp { DisplayName = app }],
        Updates = [new ReportedUpdate { AppId = app }],
        Events = [new ReportedEvent { OccurredUtc = DateTimeOffset.UtcNow, Kind = ReportedEventKind.InstallFailed, AppId = app, Message = message }],
    };

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private sealed class TestFailure : Exception;

    private sealed class RetryOnTestFailure(ExecutionStrategyDependencies dependencies) : ExecutionStrategy(dependencies, 3, TimeSpan.FromMilliseconds(1))
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TestFailure;
    }

    /// <summary>Fails the given number of saves after their rows were written, so only a rollback can undo them.</summary>
    private sealed class FailAfterSave : SaveChangesInterceptor
    {
        public int Failures { get; set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Failures <= 0) return new ValueTask<int>(result);
            Failures--;
            throw new TestFailure();
        }
    }
}
