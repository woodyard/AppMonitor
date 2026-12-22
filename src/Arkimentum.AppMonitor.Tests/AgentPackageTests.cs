using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Inventory;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Prerequisites;
using Arkimentum.AppMonitor.Service;
using Arkimentum.AppMonitor.Service.State;
using Arkimentum.AppMonitor.Service.Update;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>Download, verification and extraction of an agent update, end to end but for the installer (testing mode never starts it).</summary>
public sealed class AgentPackageTests : IDisposable
{
    private const string Feed = "https://example.invalid/manifest.json", Package = "https://example.invalid/agent.zip";
    private readonly string _registry = @"SOFTWARE\Arkimentum.AppMonitor.Tests\" + Guid.NewGuid().ToString("N");
    private readonly string _state = Path.Combine(Path.GetTempPath(), "AppMonitorTests", Guid.NewGuid().ToString("N"));
    private readonly RegistryKey _hive;
    private readonly PipeServer _pipe = new(NullLogger<PipeServer>.Instance, "ArkimentumTest-" + Guid.NewGuid().ToString("N"));

    public AgentPackageTests()
    {
        _hive = Registry.CurrentUser.CreateSubKey(_registry, writable: true)!;
        using var key = _hive.CreateSubKey(AgentSettings.RegistryRoot);
        key.SetValue("AgentUpdateFeedUrl", Feed);
        key.SetValue("StateDirectory", _state);
        key.SetValue("LogDirectory", Path.Combine(_state, "Logs"));
    }

    public void Dispose()
    {
        _hive.Dispose();
        try { Registry.CurrentUser.DeleteSubKeyTree(_registry, false); } catch { }
        try { Directory.Delete(_state, true); } catch { }
    }

    private sealed class Responses(byte[] zip, string sha) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            HttpContent content = request.RequestUri!.AbsoluteUri == Package
                ? new ByteArrayContent(zip)
                : new StringContent(JsonSerializer.Serialize(new ReleaseManifest { Version = "99.0.0", Channel = "stable", PackageUrl = Package, Sha256 = sha, SizeBytes = zip.Length }, CloudJson.Options));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }

    private static byte[] Zip(params string[] names)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in names)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write("released " + name);
            }
        return memory.ToArray();
    }

    private static readonly byte[] Complete = Zip("Install-ArkimentumAppMonitor.ps1", "Service/Arkimentum.AppMonitor.Service.exe");
    private static string Sha(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

    private AgentUpdater Updater(byte[] zip, string? sha = null)
    {
        var logs = NullLoggerFactory.Instance;
        var settings = new SettingsProvider(new RegistryConfigurationReader(NullLogger<RegistryConfigurationReader>.Instance, null, _hive), NullLogger<SettingsProvider>.Instance);
        var coordinator = new UpdateCoordinator(NullLogger<UpdateCoordinator>.Instance, logs, settings, new StateStore(NullLogger<StateStore>.Instance), _pipe,
            new InstalledAppScanner(NullLogger<InstalledAppScanner>.Instance), new TrayLauncher(NullLogger<TrayLauncher>.Instance, _pipe),
            new PrerequisiteManager(NullLogger<PrerequisiteManager>.Instance));
        settings.Reload();
        return new AgentUpdater(NullLogger<AgentUpdater>.Instance, logs, settings, coordinator,
            new AgentUpdaterOptions { StateDirectory = _state, DryRun = true, Handler = new Responses(zip, sha ?? Sha(zip)), ServiceDirectory = _state });
    }

    private string[] Packages() => Directory.Exists(Path.Combine(_state, "AgentUpdates")) ? Directory.GetDirectories(Path.Combine(_state, "AgentUpdates")) : [];

    [Fact]
    public async Task Every_update_is_extracted_into_a_new_folder_and_never_into_one_that_was_there()
    {
        var existing = Path.Combine(_state, "AgentUpdates", "99.0.0");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "Install-ArkimentumAppMonitor.ps1"), "not released");
        var updater = Updater(Complete);

        var outcome = await updater.UpdateAsync("test", null, CancellationToken.None);

        Assert.True(outcome.Action == AgentUpdateAction.WouldLaunch, outcome.Reason);
        Assert.NotEqual(existing, outcome.PackageDirectory);
        Assert.StartsWith(existing + "-", outcome.PackageDirectory!);
        Assert.Equal("released Install-ArkimentumAppMonitor.ps1", File.ReadAllText(Path.Combine(outcome.PackageDirectory!, "Install-ArkimentumAppMonitor.ps1")));
        Assert.True(File.Exists(Path.Combine(outcome.PackageDirectory!, "Service", "Arkimentum.AppMonitor.Service.exe")));

        var second = await updater.UpdateAsync("test", null, CancellationToken.None);
        Assert.NotEqual(outcome.PackageDirectory, second.PackageDirectory);
        await updater.UpdateAsync("test", null, CancellationToken.None);
        Assert.InRange(Packages().Length, 2, 3);   // the two most recent, plus the one just made
        Assert.False(File.Exists(updater.MarkerPath));
    }

    [Fact]
    public async Task A_package_that_is_not_installed_leaves_nothing_behind()
    {
        Assert.Equal(AgentUpdateAction.Failed, (await Updater(Complete, new string('a', 64)).UpdateAsync("test", null, CancellationToken.None)).Action);
        Assert.Empty(Packages());
        Assert.Equal(AgentUpdateAction.Failed, (await Updater(Zip("readme.txt")).UpdateAsync("test", null, CancellationToken.None)).Action);
        Assert.Empty(Packages());
        Assert.Equal(AgentUpdateAction.Failed, (await Updater([1, 2, 3]).UpdateAsync("test", null, CancellationToken.None)).Action);
        Assert.Empty(Packages());
    }

    [Theory]
    [InlineData(-29, true)]
    [InlineData(-31, false)]
    [InlineData(4, true)]      // a clock that was corrected during the restart
    [InlineData(6, false)]
    [InlineData(600000, false)]
    public void A_marker_counts_for_half_an_hour_and_never_from_the_future(int startedMinutesFromNow, bool current)
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(current, AgentUpdater.IsMarkerCurrent(now.AddMinutes(startedMinutesFromNow), now));
    }

    [Theory]
    [InlineData(-1, AgentUpdateAction.Blocked)]
    [InlineData(1_000_000, AgentUpdateAction.WouldLaunch)]
    public async Task A_marker_blocks_the_next_update_only_while_it_is_current(int startedMinutesFromNow, AgentUpdateAction expected)
    {
        Directory.CreateDirectory(_state);
        File.WriteAllText(Path.Combine(_state, "update-pending.json"),
            $$"""{"fromVersion":"1.0.0","toVersion":"98.0.0","startedUtc":"{{DateTimeOffset.UtcNow.AddMinutes(startedMinutesFromNow):o}}"}""");
        Assert.Equal(expected, (await Updater(Complete).UpdateAsync("test", null, CancellationToken.None)).Action);
    }
}
