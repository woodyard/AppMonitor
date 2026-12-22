using Arkimentum.AppMonitor.Api.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Arkimentum.AppMonitor.Api.Tests;

/// <summary>Publishing writes only over the version it was checked against, whatever happened since the check.</summary>
public sealed class ConfigConcurrencyTests : IDisposable
{
    private readonly TestHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task A_version_published_after_the_check_is_not_overwritten()
    {
        var (organization, _) = await _harness.SeedOrganizationAsync();
        Assert.True(await StoreAsync(organization.Id, null, "1-aaaaaaaa"));
        Assert.True(await StoreAsync(organization.Id, "1-aaaaaaaa", "2-bbbbbbbb"));

        // Checked against version 1, written after version 2 went live.
        Assert.False(await StoreAsync(organization.Id, "1-aaaaaaaa", "2-cccccccc"));
        // The same for two first saves.
        Assert.False(await StoreAsync(organization.Id, null, "1-dddddddd"));

        Assert.Equal("2-bbbbbbbb", (await _harness.Db.OrganizationConfigs.AsNoTracking().SingleAsync()).ConfigVersion);
        Assert.Equal(["1-aaaaaaaa", "2-bbbbbbbb"], await _harness.Db.OrganizationConfigHistory.OrderBy(h => h.Id).Select(h => h.ConfigVersion).ToListAsync());
        Assert.Equal(2, await _harness.Db.AuditLog.CountAsync(a => a.Action == "config.updated"));
    }

    [Fact]
    public async Task Storing_the_same_version_again_after_a_lost_answer_counts_as_stored()
    {
        var (organization, _) = await _harness.SeedOrganizationAsync();
        Assert.True(await StoreAsync(organization.Id, null, "1-aaaaaaaa"));
        Assert.True(await StoreAsync(organization.Id, "1-aaaaaaaa", "2-bbbbbbbb"));
        Assert.True(await StoreAsync(organization.Id, "1-aaaaaaaa", "2-bbbbbbbb"));
        Assert.Equal(2, await _harness.Db.OrganizationConfigHistory.CountAsync());
    }

    [Fact]
    public async Task A_caller_without_a_base_version_still_publishes_over_the_current_one()
    {
        var (organization, _) = await _harness.SeedOrganizationAsync();
        for (var i = 1; i <= 3; i++)
        {
            var settings = new SettingsDocument();
            settings.Global["ScanIntervalMinutes"] = SettingValue.From(100 + i);
            var outcome = await _harness.Admin.PutConfigAsync(TestHarness.CustomerAdmin, organization.Id, new OrganizationConfigUpdateRequest { Settings = settings }, i == 3 ? "*" : null, default);
            Assert.Equal(200, outcome.Status);
            Assert.StartsWith($"{i}-", outcome.Value!.ConfigVersion);
        }
    }

    private Task<bool> StoreAsync(Guid organizationId, string? current, string next) =>
        _harness.Admin.TryStoreConfigAsync(TestHarness.CustomerAdmin, organizationId, current, next, "{}", _harness.Time.GetUtcNow(), null, default);
}
