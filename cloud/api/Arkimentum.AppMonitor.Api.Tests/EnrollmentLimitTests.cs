using System.Net;
using Arkimentum.AppMonitor.Api.Contracts;
using Arkimentum.AppMonitor.Api.Data;
using Arkimentum.AppMonitor.Api.Functions;
using Arkimentum.AppMonitor.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Arkimentum.AppMonitor.Api.Tests;

/// <summary>Whom the enrollment limits count, which address counts, and what the audit log says about a second enrollment.</summary>
public sealed class EnrollmentLimitTests
{
    [Fact]
    public async Task Attempts_with_a_wrong_key_do_not_use_up_the_organizations_budget()
    {
        using var harness = new TestHarness(new ServerOptions { EnrollLimitPerIp = 100, EnrollLimitPerOrganization = 2 });
        var (organization, key) = await harness.SeedOrganizationAsync();

        for (var i = 0; i < 5; i++)
            Assert.Equal(401, (await harness.Devices.EnrollAsync(Request(organization.Id, "wrong", $"g{i}"), "203.0.113.5", default)).Status);

        Assert.Equal(200, (await harness.Devices.EnrollAsync(Request(organization.Id, key, "a"), "198.51.100.1", default)).Status);
        Assert.Equal(200, (await harness.Devices.EnrollAsync(Request(organization.Id, key, "b"), "198.51.100.2", default)).Status);
        var blocked = await harness.Devices.EnrollAsync(Request(organization.Id, key, "c"), "198.51.100.3", default);
        Assert.Equal(429, blocked.Status);
        Assert.True(blocked.RetryAfterSeconds > 0);
        Assert.Equal(2, await harness.Db.Devices.CountAsync());
    }

    [Fact]
    public async Task Attempts_with_a_wrong_key_are_limited_per_address()
    {
        using var harness = new TestHarness(new ServerOptions { EnrollLimitPerIp = 2 });
        var (organization, _) = await harness.SeedOrganizationAsync();
        Assert.Equal(401, (await harness.Devices.EnrollAsync(Request(organization.Id, "wrong", "g"), "203.0.113.5", default)).Status);
        Assert.Equal(401, (await harness.Devices.EnrollAsync(Request(organization.Id, "wrong", "g"), "203.0.113.5", default)).Status);
        Assert.Equal(429, (await harness.Devices.EnrollAsync(Request(organization.Id, "wrong", "g"), "203.0.113.5", default)).Status);
    }

    [Fact]
    public async Task A_site_behind_one_address_can_enroll_by_default()
    {
        using var harness = new TestHarness(new ServerOptions());
        var (organization, key) = await harness.SeedOrganizationAsync();
        for (var i = 0; i < 60; i++)
            Assert.Equal(200, (await harness.Devices.EnrollAsync(Request(organization.Id, key, $"g{i}"), "203.0.113.5", default)).Status);
    }

    [Theory]
    // The platform already moved the last hop into the remote address; what is left in the header is the caller's own.
    [InlineData("198.51.100.77", "203.0.113.5", "203.0.113.5")]
    [InlineData(null, "203.0.113.5", "203.0.113.5")]
    // Only the header: the last hop, without its port.
    [InlineData("198.51.100.77, 203.0.113.5:51234", null, "203.0.113.5")]
    [InlineData("198.51.100.77, 203.0.113.5:51234", "127.0.0.1", "203.0.113.5")]
    [InlineData("198.51.100.77,[2001:db8::1]:51234", "::1", "2001:db8::1")]
    // An internal hop in between is not the caller.
    [InlineData("198.51.100.77, 203.0.113.5:51234", "10.1.2.3", "203.0.113.5")]
    [InlineData("203.0.113.5:51234, 169.254.1.1", "::ffff:127.0.0.1", "203.0.113.5")]
    [InlineData(null, "::ffff:203.0.113.5", "203.0.113.5")]
    // Nothing better than an internal address, or nothing at all.
    [InlineData("10.1.2.3:4711", "127.0.0.1", "10.1.2.3")]
    [InlineData("198.51.100.77, unknown", null, "unknown")]
    [InlineData(null, null, "unknown")]
    public void The_address_nearest_to_the_service_counts(string? forwardedFor, string? remote, string expected) =>
        Assert.Equal(expected, HttpHelpers.ClientAddress(forwardedFor, remote is null ? null : IPAddress.Parse(remote)));

    [Fact]
    public async Task The_audit_log_tells_an_active_device_from_a_deleted_one()
    {
        using var harness = new TestHarness();
        var (organization, key) = await harness.SeedOrganizationAsync();
        var device = (await harness.Devices.EnrollAsync(Request(organization.Id, key, "guid"), "203.0.113.5", default)).Value!.DeviceId;
        await harness.Devices.EnrollAsync(Request(organization.Id, key, "guid"), "203.0.113.6", default);
        await harness.Admin.DeleteDeviceAsync(TestHarness.CustomerAdmin, organization.Id, device, default);
        await harness.Devices.EnrollAsync(Request(organization.Id, key, "guid"), "203.0.113.7", default);

        var entries = await harness.Db.AuditLog.AsNoTracking().Where(a => a.Action.StartsWith("device.") && a.Action != "device.deleted").OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(["device.enrolled", "device.reenrolled", "device.reenrolled"], entries.Select(e => e.Action));
        Assert.DoesNotContain("already active", entries[0].Details);
        Assert.Contains("already active", entries[1].Details);
        Assert.Contains("203.0.113.6", entries[1].Details);
        Assert.Contains("had been deleted", entries[2].Details);
    }

    [Fact]
    public async Task New_commands_reach_a_device_that_never_acknowledges()
    {
        using var harness = new TestHarness();
        var (organization, key) = await harness.SeedOrganizationAsync();
        var enrolled = (await harness.Devices.EnrollAsync(Request(organization.Id, key, "guid"), "203.0.113.5", default)).Value!;
        var identity = new Security.DeviceIdentity(enrolled.DeviceId, organization.Id, organization.Name, "PC");
        for (var i = 0; i < 25; i++) Add(i);
        await harness.Db.SaveChangesAsync();

        var first = (await harness.Devices.GetConfigAsync(identity, null, default)).Value!.Commands;
        Assert.Equal(DeviceService.MaxCommandsPerResponse, first.Count);
        var second = (await harness.Devices.GetConfigAsync(identity, null, default)).Value!.Commands;
        Assert.Equal(["20", "21", "22", "23", "24"], second.Select(c => c.Argument).TakeLast(5));
        Assert.Equal(second.OrderBy(c => c.IssuedUtc).Select(c => c.CommandId), second.Select(c => c.CommandId));

        void Add(int i) => harness.Db.DeviceCommands.Add(new DeviceCommandRow
        {
            Id = Guid.NewGuid(), DeviceId = enrolled.DeviceId, OrganizationId = organization.Id,
            Kind = DeviceCommandKind.ScanNow, Argument = i.ToString(), IssuedUtc = harness.Time.GetUtcNow().AddMinutes(i),
        });
    }

    private static EnrollRequest Request(Guid organizationId, string key, string machineGuid) => new()
    {
        OrganizationId = organizationId, EnrollmentKey = key, DeviceName = "PC", MachineGuid = machineGuid,
    };
}
