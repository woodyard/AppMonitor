using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Inventory;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Prerequisites;
using Arkimentum.AppMonitor.Service;
using Arkimentum.AppMonitor.Service.Policy;
using Arkimentum.AppMonitor.Service.State;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// The state file survives a bad write (backup, unreadable file put aside), and an instance that never loaded it - the
/// one-shot command-line modes next to the running service - never writes it.
/// </summary>
public sealed class StateStoreRecoveryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("appmon-state-").FullName;
    private readonly AgentSettings _settings;
    private readonly string _path;
    private readonly StateStore _store = new(NullLogger<StateStore>.Instance);

    public StateStoreRecoveryTests()
    {
        _settings = new AgentSettings { StateDirectory = _dir };
        _path = StateStore.PathFor(_settings);
    }

    public void Dispose()
    {
        foreach (var f in Directory.GetFiles(_dir)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_dir, recursive: true);
    }

    private static ServiceState With(params string[] appIds)
    {
        var state = new ServiceState();
        foreach (var id in appIds)
        {
            var u = new PendingUpdate { AppId = id, Context = InstallContext.System, AvailableVersion = "2.0", DeferralCount = 2 };
            state.Updates[u.Key] = u;
        }
        return state;
    }

    private static string[] Apps(ServiceState state) => [.. state.Updates.Values.Select(u => u.AppId).Order()];

    [Fact]
    public void A_save_keeps_the_state_before_it_as_the_backup_and_leaves_no_temporary_file()
    {
        _store.Save(_settings, With("a"));
        Assert.False(File.Exists(StateStore.BackupPathFor(_settings)));

        _store.Save(_settings, With("a", "b"));

        Assert.Equal(["a", "b"], Apps(_store.Load(_settings)));
        Assert.Contains("\"a|System|-\"", File.ReadAllText(StateStore.BackupPathFor(_settings)));
        Assert.DoesNotContain("\"b|System|-\"", File.ReadAllText(StateStore.BackupPathFor(_settings)));
        Assert.Equal(["state.json", "state.json.bak"], Directory.GetFiles(_dir).Select(Path.GetFileName).Order());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"Updates\": { \"a|Sys")]
    [InlineData("\0\0\0\0\0\0\0\0")]
    public void An_unreadable_state_file_is_put_aside_and_the_backup_is_used(string content)
    {
        _store.Save(_settings, With("a"));
        _store.Save(_settings, With("a", "b"));
        File.WriteAllText(_path, content);

        var back = new StateStore(NullLogger<StateStore>.Instance).Load(_settings);

        Assert.Equal(["a"], Apps(back));
        Assert.Equal(2, back.Updates["A|system|-"].DeferralCount);
        Assert.Equal(content, File.ReadAllText(StateStore.UnreadablePathFor(_settings)));
        // The good state is in place again, and the unreadable one never becomes the backup.
        Assert.Equal(["a"], Apps(_store.Load(_settings)));
        _store.Save(_settings, With("c"));
        Assert.Contains("\"a|System|-\"", File.ReadAllText(StateStore.BackupPathFor(_settings)));
    }

    [Fact]
    public void Without_a_usable_backup_an_unreadable_state_starts_empty_but_is_kept()
    {
        File.WriteAllText(_path, "not json");
        File.WriteAllText(StateStore.BackupPathFor(_settings), "not json either");

        Assert.Empty(_store.Load(_settings).Updates);

        Assert.False(File.Exists(_path));
        Assert.Equal("not json", File.ReadAllText(StateStore.UnreadablePathFor(_settings)));
    }

    [Fact]
    public void A_removed_state_file_is_a_fresh_start_even_with_a_backup()
    {
        _store.Save(_settings, With("a"));
        _store.Save(_settings, With("a"));
        File.Delete(_path);

        Assert.Empty(_store.Load(_settings).Updates);
    }

    [Fact]
    public void A_file_that_is_open_elsewhere_for_a_moment_is_still_read()
    {
        _store.Save(_settings, With("a"));
        var held = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        // A thread of its own: on a busy build agent the thread pool can take longer than the store waits.
        var release = new Thread(() => { Thread.Sleep(300); held.Dispose(); });
        release.Start();

        Assert.Equal(["a"], Apps(_store.Load(_settings)));
        release.Join();
        Assert.False(File.Exists(StateStore.UnreadablePathFor(_settings)));
    }

    [Fact]
    public void A_read_only_state_file_is_still_replaced()
    {
        _store.Save(_settings, With("a"));
        File.SetAttributes(_path, FileAttributes.ReadOnly);

        _store.Save(_settings, With("b"));
        _store.Save(_settings, With("c"));

        Assert.Equal(["c"], Apps(_store.Load(_settings)));
        Assert.Contains("\"b|System|-\"", File.ReadAllText(StateStore.BackupPathFor(_settings)));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Leftover_temporary_files_of_the_store_are_removed_at_load_and_no_others()
    {
        _store.Save(_settings, With("a"));
        var other = Path.Combine(_dir, "cloud-config.json.tmp");
        foreach (var f in new[] { _path + ".tmp", _path + ".0123abcd.tmp", other }) File.WriteAllText(f, "x");

        _store.Load(_settings, readOnly: true);
        Assert.Equal(3, Directory.GetFiles(_dir, "*.tmp").Length);

        _store.Load(_settings);
        Assert.Equal([other], Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void A_read_only_load_changes_nothing()
    {
        _store.Save(_settings, With("a"));
        _store.Save(_settings, With("a", "b"));
        File.WriteAllText(_path, "torn");

        Assert.Equal(["a"], Apps(_store.Load(_settings, readOnly: true)));

        Assert.Equal("torn", File.ReadAllText(_path));
        Assert.False(File.Exists(StateStore.UnreadablePathFor(_settings)));
    }

    private UpdateCoordinator Coordinator()
    {
        // An empty configuration from nowhere (the reader is only asked by Reload), and the test's own state folder.
        var reader = new RegistryConfigurationReader(NullLogger<RegistryConfigurationReader>.Instance, catalog: null, Microsoft.Win32.Registry.CurrentUser);
        var provider = new SettingsProvider(reader, NullLogger<SettingsProvider>.Instance) { Overrides = _ => _settings };
        var pipe = new PipeServer(NullLogger<PipeServer>.Instance, "appmon-test-" + Guid.NewGuid().ToString("N"));
        return new UpdateCoordinator(NullLogger<UpdateCoordinator>.Instance, NullLoggerFactory.Instance, provider, _store, pipe,
            new InstalledAppScanner(NullLogger<InstalledAppScanner>.Instance), new TrayLauncher(NullLogger<TrayLauncher>.Instance, pipe),
            new PrerequisiteManager(NullLogger<PrerequisiteManager>.Instance));
    }

    [Fact]
    public async Task An_instance_that_never_started_does_not_write_the_state()
    {
        _store.Save(_settings, With("a"));
        var before = File.ReadAllText(_path);

        await using (var status = Coordinator()) status.RecordEvent(ReportedEventKind.AgentUpdated);
        Assert.Equal(before, File.ReadAllText(_path));

        await using (var report = Coordinator())
        {
            report.LoadStateForCli();
            Assert.Single(report.TrackedUpdates());
            // The running service moves on meanwhile.
            _store.Save(_settings, With("a", "b"));
        }
        Assert.Equal(["a", "b"], Apps(_store.Load(_settings)));
    }

    [Fact]
    public void An_attempt_that_ended_without_a_result_makes_the_update_available_again()
    {
        var u = With("a").Updates.Values.Single();
        u.InstallRequested = true;
        u.ForceCloseAtUtc = DateTimeOffset.UtcNow;
        PolicyEngine.MarkInstalling(u, DateTimeOffset.UtcNow);

        Assert.True(PolicyEngine.ReleaseInterrupted(u));

        Assert.Equal(UpdateState.Available, u.State);
        Assert.Null(u.InstallStartedUtc);
        Assert.Null(u.InstallPhase);
        Assert.Null(u.ForceCloseAtUtc);
        Assert.True(u.InstallRequested);
        Assert.Equal(0, u.FailureCount);
        u.State = UpdateState.Installed;
        Assert.False(PolicyEngine.ReleaseInterrupted(u));
        Assert.Equal(UpdateState.Installed, u.State);
    }
}
