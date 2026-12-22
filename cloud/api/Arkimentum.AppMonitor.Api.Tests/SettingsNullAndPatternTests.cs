using System.Text.Json;
using Xunit;
using ApiWire = global::Arkimentum.AppMonitor.Api.Contracts;
using CoreCloud = global::Arkimentum.AppMonitor.Cloud;
using CoreConfig = global::Arkimentum.AppMonitor.Configuration;

namespace Arkimentum.AppMonitor.Api.Tests;

/// <summary>
/// Documents with null values, repeated names or unusable patterns: both copies of the rules report the same problems,
/// and neither one trips over the document itself.
/// </summary>
public sealed class SettingsNullAndPatternTests
{
    public static TheoryData<string, string[]> Documents => new()
    {
        { """{"global":{"LogLevel":null}}""", ["'LogLevel' has no value (null)."] },
        { """{"apps":{"chrome":null}}""", ["App 'chrome' has no settings (null)."] },
        { """{"apps":{"chrome":{"Mandatory":null,"Enabled":true}}}""", [@"'chrome\Mandatory' has no value (null)."] },
        { """{"global":{"ScanOnStartup":true,"scanonstartup":true}}""", ["is set more than once"] },
        { """{"apps":{"chrome":{"Enabled":true},"Chrome":{"Enabled":false}}}""", ["is listed more than once"] },
        { """{"apps":{"chrome":{"Enabled":true,"ENABLED":false}}}""", ["is set more than once"] },
        { """{"global":null,"apps":null}""", [] },
        { """{"global":{"LogLevel":"Warning"},"apps":{"chrome":{"Enabled":true}}}""", [] },
    };

    [Theory]
    [MemberData(nameof(Documents))]
    public void Both_copies_report_the_same_problems(string json, string[] expected)
    {
        // The way the request body arrives in the API and the response on the device: through the wire options.
        var api = JsonSerializer.Deserialize<ApiWire.SettingsDocument>(json, ApiWire.CloudJson.Options)!;
        var core = JsonSerializer.Deserialize<CoreConfig.SettingsDocument>(json, CoreCloud.CloudJson.Options)!;
        api.Normalize();
        core.Normalize();

        Check(api.Validate());
        Assert.Equal(api.Validate(), core.Validate());
        Assert.Equal(core.Validate(), CoreConfig.SettingsDocument.FromJson(json).Validate());

        // Normalizing again must not forget what the first time left out, and what is left is usable.
        api.Normalize();
        Check(api.Validate());
        Assert.All(api.Global.Values, Assert.NotNull);
        Assert.All(api.Apps.Values, app => Assert.All(app.Values, Assert.NotNull));

        void Check(IReadOnlyList<string> problems)
        {
            Assert.Equal(expected.Length, problems.Count);
            for (var i = 0; i < expected.Length; i++) Assert.Contains(expected[i], problems[i]);
        }
    }

    [Theory]
    [InlineData("""{"global":{"LogLevel":null}}""")]
    [InlineData("""{"apps":{"chrome":null}}""")]
    [InlineData("""{"apps":{"chrome":{"Mandatory":null}}}""")]
    public void Validate_copes_with_a_document_nobody_normalized(string json)
    {
        var api = JsonSerializer.Deserialize<ApiWire.SettingsDocument>(json, ApiWire.CloudJson.Options)!.Validate();
        Assert.Single(api);
        Assert.Equal(api, JsonSerializer.Deserialize<CoreConfig.SettingsDocument>(json, CoreCloud.CloudJson.Options)!.Validate());
    }

    [Fact]
    public async Task Publishing_a_null_value_is_a_validation_error()
    {
        using var harness = new TestHarness();
        var (organization, _) = await harness.SeedOrganizationAsync();
        foreach (var json in new[] { """{"global":{"LogLevel":null}}""", """{"apps":{"chrome":null}}""", """{"apps":{"a":{},"A":{}}}""" })
        {
            var settings = JsonSerializer.Deserialize<ApiWire.SettingsDocument>(json, ApiWire.CloudJson.Options)!;
            var outcome = await harness.Admin.PutConfigAsync(TestHarness.CustomerAdmin, organization.Id, new ApiWire.OrganizationConfigUpdateRequest { Settings = settings }, null, default);
            Assert.Equal(400, outcome.Status);
            Assert.Equal(Services.ErrorCodes.ValidationFailed, outcome.Error!.Code);
        }
        Assert.Empty(harness.Db.OrganizationConfigs);
    }

    [Theory]
    [InlineData("DetectDisplayNameRegex", "^Contoso (", false)]
    [InlineData("DetectPublisherRegex", "*Contoso", false)]
    [InlineData("VersionRegex", "[0-9", false)]
    [InlineData("DetectDisplayNameRegex", @"^Notepad\+\+", true)]
    [InlineData("DetectDisplayNameRegex", @"  ^PowerShell(?: 7(?!.*preview)|$) ", true)]
    [InlineData("VersionRegex", "\"tag\":\\s*\"(?<version>[^\"]+)\"", true)]
    [InlineData("DetectPublisherRegex", "", true)]
    // Not a pattern, so nobody compiles it.
    [InlineData("DisplayName", "Contoso (", true)]
    public void Patterns_have_to_compile(string name, string pattern, bool valid)
    {
        var problems = Problems(name, pattern);
        Assert.Equal(valid, problems.Count == 0);
        if (!valid) Assert.Contains("is not a valid regular expression", Assert.Single(problems));
    }

    [Fact]
    public void Every_pattern_in_the_catalog_is_accepted()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "catalog", "catalog.json"))) folder = folder.Parent;
        Assert.NotNull(folder);
        using var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder.FullName, "catalog", "catalog.json")));

        var count = 0;
        Visit(catalog.RootElement);
        Assert.True(count > 20);

        void Visit(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) Visit(item);
            if (element.ValueKind != JsonValueKind.Object) return;
            foreach (var property in element.EnumerateObject())
            {
                Visit(property.Value);
                if (!property.Name.EndsWith("Regex", StringComparison.Ordinal) || property.Value.ValueKind != JsonValueKind.String) continue;
                count++;
                Assert.Empty(Problems(char.ToUpperInvariant(property.Name[0]) + property.Name[1..], property.Value.GetString()!));
            }
        }
    }

    private static IReadOnlyList<string> Problems(string name, string pattern)
    {
        var api = new ApiWire.SettingsDocument();
        api.GetOrAddApp("contoso")[name] = ApiWire.SettingValue.From(pattern);
        var core = new CoreConfig.SettingsDocument();
        core.GetOrAddApp("contoso")[name] = CoreConfig.SettingValue.From(pattern);
        Assert.Equal(api.Validate(), core.Validate());
        return api.Validate();
    }
}
