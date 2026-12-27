using System.Diagnostics;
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
using Arkimentum.AppMonitor.Service.Cloud;
using Arkimentum.AppMonitor.Service.State;
using Arkimentum.AppMonitor.Service.Update;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// What becomes of an agent update that fails, of an "Update agent" command that cannot be carried out at once, and of a
/// feed that is the cloud API's mirror. Testing mode: the installer is never started.
/// </summary>
public sealed class AgentUpdateFailureTests : IDisposable
{
    private const string Feed = "https://example.invalid/manifest.json", PackageUrl = "https://example.invalid/agent.zip";
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Current = UpdateCoordinator.ServiceVersion;
    private static readonly byte[] Complete = Zip();

    private readonly string _registry = @"SOFTWARE\Arkimentum.AppMonitor.Tests\" + Guid.NewGuid().ToString("N");
    private readonly string _state = Path.Combine(Path.GetTempPath(), "AppMonitorTests", Guid.NewGuid().ToString("N"));
    private readonly RegistryKey _hive;
    private readonly PipeServer _pipe = new(NullLogger<PipeServer>.Instance, "ArkimentumTest-" + Guid.NewGuid().ToString("N"));
    private readonly Responses _responses = new();
    private UpdateCoordinator _coordinator = null!;

    public AgentUpdateFailureTests()
    {
        _hive = Registry.CurrentUser.CreateSubKey(_registry, writable: true)!;
        using var key = _hive.CreateSubKey(AgentSettings.RegistryRoot);
        key.SetValue("AgentUpdateFeedUrl", Feed);
        key.SetValue("StateDirectory", _state);
        key.SetValue("LogDirectory", Path.Combine(_state, "Logs"));
        Directory.CreateDirectory(_state);
    }

    public void Dispose()
    {
        _hive.Dispose();
        try { Registry.CurrentUser.DeleteSubKeyTree(_registry, false); } catch { }
        try { Directory.Delete(_state, true); } catch { }
    }

    private sealed class Responses : HttpMessageHandler
    {
        public string Version { get; set; } = "99.0.0";
        public string? Sha { get; set; }
        public byte[] Package { get; set; } = Complete;
        public int Downloads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            HttpContent content;
            if (request.RequestUri!.AbsoluteUri == PackageUrl) { Downloads++; content = new ByteArrayContent(Package); }
            else content = new StringContent(JsonSerializer.Serialize(Manifest(Version, Sha), CloudJson.Options));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }

        protected override void Dispose(bool disposing) { }
    }

    private static ReleaseManifest Manifest(string version, string? sha = null) => new()
    {
        Version = version, Channel = "stable", PackageUrl = PackageUrl,
        Sha256 = sha ?? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Complete)).ToLowerInvariant(),
    };

    private static byte[] Zip()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in new[] { "Install-ArkimentumAppMonitor.ps1", "Service/Arkimentum.AppMonitor.Service.exe" })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(name);
            }
        return memory.ToArray();
    }

    /// <summary>A service that has just started on the same device: nothing but the state directory carries over.</summary>
    private AgentUpdater Start(Func<AgentSettings, AgentSettings>? overrides = null) => Start(out _, overrides);

    private AgentUpdater Start(out SettingsProvider settings, Func<AgentSettings, AgentSettings>? overrides = null)
    {
        var logs = NullLoggerFactory.Instance;
        settings = new SettingsProvider(new RegistryConfigurationReader(NullLogger<RegistryConfigurationReader>.Instance, null, _hive), NullLogger<SettingsProvider>.Instance) { Overrides = overrides };
        _coordinator = new UpdateCoordinator(NullLogger<UpdateCoordinator>.Instance, logs, settings, new StateStore(NullLogger<StateStore>.Instance), _pipe,
            new InstalledAppScanner(NullLogger<InstalledAppScanner>.Instance), new TrayLauncher(NullLogger<TrayLauncher>.Instance, _pipe),
            new PrerequisiteManager(NullLogger<PrerequisiteManager>.Instance));
        settings.Reload();
        return new AgentUpdater(NullLogger<AgentUpdater>.Instance, logs, settings, _coordinator,
            new AgentUpdaterOptions { StateDirectory = _state, DryRun = true, Handler = _responses, ServiceDirectory = Path.Combine(_state, "Service") });
    }

    private CloudSyncService StartSync(Func<AgentSettings, AgentSettings>? overrides = null, bool cliOnly = false)
    {
        var updater = Start(out var settings, overrides);
        return new CloudSyncService(NullLogger<CloudSyncService>.Instance, NullLoggerFactory.Instance, settings, _coordinator,
            new CloudConfigCache(NullLogger<CloudConfigCache>.Instance, _state), new DeviceCredentialStore(NullLogger<DeviceCredentialStore>.Instance, _state),
            new InstalledAppScanner(NullLogger<InstalledAppScanner>.Instance), new JsonCatalogProvider(NullLogger<JsonCatalogProvider>.Instance), updater,
            new CloudSyncOptions { StateDirectory = _state, DryRun = true, CliOnly = cliOnly });
    }

    private string MarkerPath => Path.Combine(_state, "update-pending.json");
    private string FailurePath => Path.Combine(_state, "update-failure.json");

    private void WriteMarker(string to, TimeSpan age, int? processId = null, DateTimeOffset? processStarted = null, string? from = null) =>
        File.WriteAllText(MarkerPath, JsonSerializer.Serialize(new AgentUpdateMarker
        {
            FromVersion = from ?? Current, ToVersion = to, StartedUtc = DateTimeOffset.UtcNow - age, PackageDirectory = _state,
            InstallerProcessId = processId, InstallerStartedUtc = processStarted,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    /// <summary>The installer has run and ended without replacing the service.</summary>
    private void WriteEndedMarker(string to, string? from = null) => WriteMarker(to, TimeSpan.FromMinutes(2), int.MaxValue - 1, DateTimeOffset.UtcNow, from);

    private void WriteRunningMarker(string to, TimeSpan age)
    {
        using var self = Process.GetCurrentProcess();   // a process that certainly runs
        WriteMarker(to, age, self.Id, self.StartTime.ToUniversalTime());
    }

    private void WriteFailure(string to, int failures, TimeSpan age, string? from = null) =>
        File.WriteAllText(FailurePath, JsonSerializer.Serialize(new AgentUpdateFailure
        {
            FromVersion = from ?? Current, ToVersion = to, Failures = failures, LastFailedUtc = DateTimeOffset.UtcNow - age, Reported = true,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    // ---------------------------------------------------------------------------------------------------- failures

    [Fact]
    public async Task An_installer_that_gave_up_within_minutes_is_a_failure_that_is_reported_once_and_not_repeated_at_once()
    {
        WriteEndedMarker("99.0.0");
        var updater = Start();

        updater.ProcessStartupMarker();

        var failed = Assert.Single(_coordinator.DrainEvents());
        Assert.Equal((ReportedEventKind.AgentUpdated, "99.0.0"), (failed.Kind, failed.ToVersion));
        Assert.StartsWith("Agent update to 99.0.0 failed (once)", failed.Message);
        Assert.False(File.Exists(MarkerPath));

        var outcome = await updater.UpdateScheduledAsync(default);
        Assert.Equal(AgentUpdateAction.BackedOff, outcome.Action);
        Assert.True(outcome.UpdateAvailable);   // the tray still offers "Update now"
        Assert.InRange(outcome.NotBeforeUtc!.Value, DateTimeOffset.UtcNow.AddMinutes(55), DateTimeOffset.UtcNow.AddMinutes(61));
        Assert.Equal(0, _responses.Downloads);

        // Every tick asks again, and so does the service after its next restart.
        Assert.False(updater.SettleLastAttempt());
        Start().ProcessStartupMarker();
        Assert.Empty(_coordinator.DrainEvents());
        Assert.Equal(AgentUpdateAction.BackedOff, (await Start().UpdateScheduledAsync(default)).Action);
    }

    [Fact]
    public async Task An_unfinished_attempt_is_counted_before_the_next_one_overwrites_its_marker()
    {
        WriteFailure("99.0.0", failures: 1, age: TimeSpan.FromHours(2));
        WriteMarker("99.0.0", TimeSpan.FromMinutes(31));   // as an agent up to 1.1.60 leaves it

        var outcome = await Start().UpdateScheduledAsync(default);

        Assert.Equal(AgentUpdateAction.BackedOff, outcome.Action);
        Assert.Contains("failed (2 times)", Assert.Single(_coordinator.DrainEvents()).Message);
        Assert.InRange(outcome.NotBeforeUtc!.Value, DateTimeOffset.UtcNow.AddHours(3.9), DateTimeOffset.UtcNow.AddHours(4.1));
    }

    [Fact]
    public async Task A_person_who_asks_is_not_held_by_an_earlier_failure()
    {
        WriteFailure("99.0.0", failures: 4, age: TimeSpan.FromMinutes(1));
        Assert.Equal(AgentUpdateAction.WouldLaunch, (await Start().UpdateAsync("requested by a tray", null, default)).Action);
    }

    [Fact]
    public async Task A_newer_release_than_the_one_that_failed_is_tried_at_once()
    {
        WriteFailure("99.0.0", failures: 4, age: TimeSpan.FromMinutes(1));
        _responses.Version = "99.0.1";
        Assert.Equal(AgentUpdateAction.WouldLaunch, (await Start().UpdateScheduledAsync(default)).Action);
    }

    [Theory]
    [InlineData(-1)]        // without its process, a young marker counts as under way
    [InlineData(-600)]      // a laptop that slept while the installer ran: it still runs, however old the marker is
    public async Task An_installer_that_still_runs_is_neither_a_failure_nor_overtaken(int startedMinutesFromNow)
    {
        if (startedMinutesFromNow == -1) WriteMarker("99.0.0", TimeSpan.FromMinutes(1));
        else WriteRunningMarker("99.0.0", TimeSpan.FromMinutes(-startedMinutesFromNow));
        var updater = Start();

        updater.ProcessStartupMarker();
        Assert.Equal(AgentUpdateAction.Blocked, (await updater.UpdateAsync("requested by a tray", null, default)).Action);

        Assert.Empty(_coordinator.DrainEvents());
        Assert.True(File.Exists(MarkerPath));
        Assert.False(File.Exists(FailurePath));
    }

    [Fact]
    public void An_update_that_went_through_forgets_the_failures_before_it()
    {
        WriteFailure(Current, failures: 3, age: TimeSpan.FromMinutes(5), from: "0.0.1");
        WriteEndedMarker(Current, from: "0.0.1");
        Start().ProcessStartupMarker();
        Assert.Equal($"Agent updated to {Current}", Assert.Single(_coordinator.DrainEvents()).Message);
        Assert.False(File.Exists(FailurePath));
    }

    /// <summary>The update failed twice, then got as far as the service but not the tray: that is a repair, not a third failure.</summary>
    [Fact]
    public void A_repair_is_not_held_by_the_failures_of_the_update_it_repairs()
    {
        var failure = new AgentUpdateFailure { FromVersion = "1.1.60", ToVersion = "1.1.61", Failures = 2, LastFailedUtc = Now };
        Assert.NotNull(AgentUpdater.HeldUntil(failure, "1.1.60", "1.1.61", Now.AddMinutes(1)));
        Assert.Null(AgentUpdater.HeldUntil(failure, "1.1.61", "1.1.61", Now.AddMinutes(1)));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 4)]
    [InlineData(3, 12)]
    [InlineData(4, 24)]
    [InlineData(40, 24)]
    public void The_wait_grows_with_every_failure_to_a_day(int failures, int hours)
    {
        var failure = new AgentUpdateFailure { FromVersion = "1.0.0", ToVersion = "1.0.1", Failures = failures, LastFailedUtc = Now };
        Assert.Equal(Now.AddHours(hours), AgentUpdater.HeldUntil(failure, "1.0.0", "1.0.1", Now.AddHours(hours).AddSeconds(-1)));
        Assert.Null(AgentUpdater.HeldUntil(failure, "1.0.0", "1.0.1", Now.AddHours(hours)));
        Assert.Null(AgentUpdater.HeldUntil(failure, "1.0.0", "1.0.1", Now.AddDays(-30)));   // the clock was wrong when it failed
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(1, null, false)]
    [InlineData(31, null, true)]
    [InlineData(31, true, false)]
    [InlineData(24 * 60, true, true)]   // it hangs
    public void An_attempt_is_over_when_its_installer_has_ended(int ageMinutes, bool? installerRuns, bool over) =>
        Assert.Equal(over, AgentUpdater.IsAttemptOver(Now.AddMinutes(-ageMinutes), installerRuns, Now));

    [Fact]
    public async Task A_package_that_does_not_match_its_manifest_is_counted_and_reported_too()
    {
        _responses.Sha = new string('a', 64);
        var updater = Start();
        var outcome = await updater.UpdateScheduledAsync(default);
        Assert.Equal(AgentUpdateAction.Failed, outcome.Action);
        Assert.True(outcome.FailureRecorded);
        Assert.Contains("SHA-256", Assert.Single(_coordinator.DrainEvents()).Message);
        Assert.Equal(AgentUpdateAction.BackedOff, (await updater.UpdateScheduledAsync(default)).Action);
        Assert.Equal(1, _responses.Downloads);
    }

    /// <summary>--check-update and --update-now end before any report is sent.</summary>
    [Fact]
    public void What_a_command_line_run_finds_is_left_for_the_service_to_report()
    {
        WriteEndedMarker("99.0.0");
        var cli = Start();
        cli.ReportsEvents = false;
        cli.ProcessStartupMarker();
        Assert.Empty(_coordinator.DrainEvents());

        Start().ProcessStartupMarker();
        Assert.Contains("failed (once)", Assert.Single(_coordinator.DrainEvents()).Message);

        WriteEndedMarker(Current, from: "0.0.1");
        cli.ProcessStartupMarker();
        Start().ProcessStartupMarker();
        Assert.Equal($"Agent updated to {Current}", Assert.Single(_coordinator.DrainEvents()).Message);
    }

    [Fact]
    public async Task A_package_that_is_no_release_is_counted_too()
    {
        _responses.Package = [0x50, 0x4B, 0x05, 0x06, .. new byte[18]];   // an empty zip
        _responses.Sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_responses.Package)).ToLowerInvariant();
        var updater = Start();
        Assert.True((await updater.UpdateScheduledAsync(default)).FailureRecorded);
        Assert.Equal(1, updater.ReadFailure()!.Failures);
    }

    /// <summary>What the updater starts is cmd.exe, which waits for the installer: the process in the marker lives as long as the installer does.</summary>
    [Fact]
    public async Task The_attempt_lasts_as_long_as_the_process_in_the_marker()
    {
        using var installer = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"/d /s /c \"\"{Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")}\" -NoProfile -Command \"[Console]::In.ReadLine()\" > \"{Path.Combine(_state, "install.log")}\" 2>&1\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;
        WriteMarker("99.0.0", TimeSpan.FromMinutes(1), installer.Id, installer.StartTime.ToUniversalTime());
        var updater = Start();

        await Task.Delay(500);
        Assert.False(updater.SettleLastAttempt());

        await installer.StandardInput.WriteLineAsync("done");
        await installer.WaitForExitAsync();
        Assert.True(updater.SettleLastAttempt());
        Assert.Single(_coordinator.DrainEvents());
    }

    // ---------------------------------------------------------------------------------------------------- the console's command

    private static readonly Guid Command = Guid.NewGuid();

    private void KeepCommand(string? target = null, TimeSpan age = default) =>
        new WaitingUpdateCommands(NullLogger.Instance, _state).Keep(new WaitingUpdateCommand
            { CommandId = Command, TargetVersion = target, IssuedBy = "admin@contoso.test", ReceivedUtc = DateTimeOffset.UtcNow - age });

    private WaitingUpdateCommand? Waiting() => new WaitingUpdateCommands(NullLogger.Instance, _state).Current;

    [Fact]
    public async Task A_command_that_is_kept_out_waits_with_its_target_and_is_carried_out_after_a_restart()
    {
        KeepCommand(target: "99.0.0");
        WriteMarker("98.0.0", TimeSpan.FromMinutes(1));   // another agent update is under way
        await StartSync().RunWaitingUpdateCommandAsync(default);
        Assert.Equal((Command, "99.0.0"), (Waiting()!.CommandId, Waiting()!.TargetVersion));
        Assert.Equal(0, _responses.Downloads);

        File.Delete(MarkerPath);
        var restarted = StartSync();
        await restarted.RunWaitingUpdateCommandAsync(default);
        await restarted.RunWaitingUpdateCommandAsync(default);

        Assert.Null(Waiting());
        Assert.Equal(1, _responses.Downloads);
        Assert.Empty(_coordinator.DrainEvents());
    }

    [Fact]
    public async Task The_target_version_of_a_command_that_waited_still_counts_and_the_console_is_told_why_nothing_happened()
    {
        KeepCommand(target: "98.0.0");
        await StartSync().RunWaitingUpdateCommandAsync(default);
        Assert.Null(Waiting());
        Assert.Equal(0, _responses.Downloads);
        var told = Assert.Single(_coordinator.DrainEvents()).Message;
        Assert.StartsWith("The agent update asked for by admin@contoso.test was not carried out", told);
        Assert.Contains("98.0.0", told);
    }

    [Fact]
    public async Task A_command_that_is_kept_out_for_a_day_is_given_up_with_the_reason()
    {
        KeepCommand(age: TimeSpan.FromHours(25));
        WriteRunningMarker("98.0.0", TimeSpan.FromMinutes(1));
        await StartSync().RunWaitingUpdateCommandAsync(default);
        Assert.Null(Waiting());
        Assert.Contains("given up after 24 hours: An update to 98.0.0", Assert.Single(_coordinator.DrainEvents()).Message);
    }

    [Theory]
    [InlineData(AgentUpdateAction.Blocked, 23, true)]
    [InlineData(AgentUpdateAction.Blocked, 24, false)]
    [InlineData(AgentUpdateAction.Launched, 0, false)]
    [InlineData(AgentUpdateAction.Failed, 0, false)]
    [InlineData(AgentUpdateAction.NoManifest, 0, false)]
    [InlineData(AgentUpdateAction.UpToDate, 0, false)]
    public void Only_a_blocked_command_waits_and_only_for_a_day(AgentUpdateAction action, int hours, bool waits) =>
        Assert.Equal(waits, CloudSyncService.KeepsWaiting(action, Now.AddHours(-hours), Now));

    [Fact]
    public void A_failure_the_updater_has_reported_is_not_reported_again_for_the_command()
    {
        Assert.Null(CloudSyncService.UpdateCommandProblem(new AgentUpdateOutcome(AgentUpdateAction.Failed, "x") { FailureRecorded = true }));
        Assert.Equal("x", CloudSyncService.UpdateCommandProblem(new AgentUpdateOutcome(AgentUpdateAction.Failed, "x")));
        Assert.Null(CloudSyncService.UpdateCommandProblem(new AgentUpdateOutcome(AgentUpdateAction.UpToDate, "x")));
    }

    [Fact]
    public void A_command_that_was_replaced_while_it_ran_does_not_take_the_newer_one_with_it()
    {
        var waiting = new WaitingUpdateCommands(NullLogger.Instance, _state);
        waiting.Keep(new WaitingUpdateCommand { CommandId = Command });
        var newer = Guid.NewGuid();
        Assert.Equal(Command, waiting.Keep(new WaitingUpdateCommand { CommandId = newer })!.CommandId);
        waiting.Remove(Command);
        Assert.Equal(newer, Waiting()!.CommandId);
    }

    // ---------------------------------------------------------------------------------------------------- the cloud API's mirror

    private static AgentSettings FromCloud(AgentSettings s, string server = "https://cloud.example.invalid", string feed = "cloud") =>
        s with { AgentUpdateFeedUrl = feed, CloudServerUrl = server, CloudOrganizationId = Guid.NewGuid().ToString() };

    /// <summary>From the registry value on: nothing between it and the mirror takes the keyword for a mistake.</summary>
    [Theory]
    [InlineData("cloud")]
    [InlineData(" Cloud ")]
    public async Task The_feed_cloud_takes_the_release_from_the_api_mirror(string feed)
    {
        using (var key = _hive.CreateSubKey(AgentSettings.RegistryRoot))
        {
            key.SetValue("AgentUpdateFeedUrl", feed);
            key.SetValue("CloudServerUrl", "https://cloud.example.invalid");
            key.SetValue("CloudOrganizationId", Guid.NewGuid().ToString());
        }
        var updater = Start();
        string? asked = null;
        updater.CloudManifestResolver = (channel, _) => { asked = channel; return Task.FromResult<ReleaseManifest?>(Manifest("99.0.0")); };

        var outcome = await updater.UpdateAsync("test", null, default);

        Assert.Equal("stable", asked);
        Assert.True(outcome.Action == AgentUpdateAction.WouldLaunch, outcome.ToString());
    }

    [Fact]
    public async Task A_mirror_that_is_not_https_is_not_asked()
    {
        var updater = Start(s => FromCloud(s, "http://localhost:7071"));
        updater.CloudManifestResolver = (_, _) => throw new InvalidOperationException("asked");
        var outcome = await updater.CheckAsync("test", null, default);
        Assert.Equal(AgentUpdateAction.NoManifest, outcome.Action);
        Assert.Contains("not https", outcome.Reason);
    }

    /// <summary>An empty mirror is an answer: it must not hold scans and installs after the start like a feed that cannot be read.</summary>
    [Fact]
    public async Task A_mirror_without_a_release_and_a_device_without_a_cloud_connection_say_so()
    {
        var updater = Start(s => FromCloud(s));
        updater.CloudManifestResolver = (_, _) => Task.FromResult<ReleaseManifest?>(null);
        var empty = await updater.CheckAsync("test", null, default);
        Assert.Equal(AgentUpdateAction.Disabled, empty.Action);
        Assert.Contains("offers no release", empty.Reason);

        var alone = await Start(s => s with { AgentUpdateFeedUrl = "cloud" }).CheckAsync("test", null, default);
        Assert.Equal(AgentUpdateAction.Disabled, alone.Action);
        Assert.Contains("cloud connection is not configured", alone.Reason);
    }

    [Fact]
    public async Task The_cloud_client_reads_the_mirror_as_the_api_answers_it()
    {
        var credential = new DeviceCredential { OrganizationId = Guid.NewGuid(), DeviceId = Guid.NewGuid(), DeviceKey = "key", ServerUrl = "https://cloud.example.invalid" };
        var published = true;
        HttpRequestMessage? asked = null;
        var handler = new Answer(request =>
        {
            asked = request;
            return published
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"version":"99.0.0","channel":"preview","packageUrl":"{{PackageUrl}}","sha256":"{{new string('a', 64)}}","sizeBytes":1}""", System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"code":"not_found","message":"No release manifest is published for channel 'preview'."}""", System.Text.Encoding.UTF8, "application/json") };
        });
        using var client = new CloudClient(NullLogger<CloudClient>.Instance, credential.ServerUrl, null, handler);

        Assert.Equal("99.0.0", (await client.GetReleaseAsync(credential, "preview", default))!.Version);
        Assert.Equal("https://cloud.example.invalid/api/v1/device/release?channel=preview", asked!.RequestUri!.AbsoluteUri);
        Assert.NotNull(asked.Headers.Authorization);
        published = false;
        Assert.Null(await client.GetReleaseAsync(credential, "preview", default));
    }

    private sealed class Answer(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }
}
