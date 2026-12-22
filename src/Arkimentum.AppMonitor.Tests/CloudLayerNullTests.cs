using System.Text.Json;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>An organization document with holes in it configures everything else it says.</summary>
public sealed class CloudLayerNullTests : IDisposable
{
    private readonly string _rootPath = @"SOFTWARE\Arkimentum.AppMonitor.Tests\" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _hive;

    public CloudLayerNullTests() => _hive = Registry.CurrentUser.CreateSubKey(_rootPath, writable: true)!;

    public void Dispose()
    {
        _hive.Dispose();
        try { Registry.CurrentUser.DeleteSubKeyTree(_rootPath, false); } catch { }
    }

    private const string Json = """
        {"global":{"ScanIntervalMinutes":45,"LogLevel":null},
         "apps":{"chrome":{"WingetId":"Google.Chrome","Mandatory":null,"DeadlineHours":48},"gone":null}}
        """;

    // Straight from the serializer, as the cached cloud-config.json is read.
    private static SettingsDocument Document(string json = Json) => JsonSerializer.Deserialize<SettingsDocument>(json, CloudJson.Options)!;

    private AgentSettings Read(SettingsDocument document) =>
        new RegistryConfigurationReader(NullLogger<RegistryConfigurationReader>.Instance, null, _hive, () => document).Read();

    [Fact]
    public void Null_values_and_applications_are_left_out()
    {
        var document = Document();
        var settings = Read(document);
        Assert.Equal(45, settings.ScanIntervalMinutes);
        Assert.Equal(new AgentSettings().LogLevel, settings.LogLevel);
        var chrome = Assert.Single(settings.Apps);
        Assert.Equal(48, chrome.DeadlineHours);
        Assert.False(chrome.Mandatory);
        Assert.Equal("Default", settings.ValueSources[@"Apps\chrome\Mandatory"]);
        Assert.True(document.Apps.ContainsKey("gone"));   // the shared cached document is not touched
    }

    [Fact]
    public void An_empty_document_changes_nothing() =>
        Assert.Equal(new AgentSettings().ScanIntervalMinutes, Read(Document("""{"global":null,"apps":null}""")).ScanIntervalMinutes);

    [Fact]
    public void The_same_application_in_another_spelling_still_gets_the_organizations_values()
    {
        using (var app = _hive.CreateSubKey(AgentSettings.RegistryRoot + @"\Apps\Chrome")) app.SetValue("DeadlineHours", 1, RegistryValueKind.DWord);
        Assert.Equal(48, Assert.Single(Read(Document()).Apps).DeadlineHours);
    }

    [Fact]
    public void The_organization_layer_leaves_them_out_too()
    {
        var layer = OrganizationLayer.Effective(new SettingsDocument(), new SettingsDocument(), Document())!;
        Assert.Equal(["ScanIntervalMinutes"], layer.Global.Keys);
        Assert.Equal(["DeadlineHours", "WingetId"], Assert.Single(layer.Apps).Value.Keys);
    }
}
