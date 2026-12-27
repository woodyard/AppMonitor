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
/// The install turn of the real coordinator with a real blocking process: what it closes, what it asks about, and what it
/// reports when Windows Installer never becomes free. The update is a web one without a download address, so no installer
/// can ever run.
/// </summary>
public sealed class InstallTurnCloseTests
{
    /// <summary>A machine-wide update never looks in session 0, where a build agent may run its tests.</summary>
    private static bool CannotBlockHere => ThrowAwayProcess.Session == 0;

    private static async Task<PendingUpdate> RunTurnAsync(Action<PendingUpdate> configure, Func<PendingUpdate, bool> done, bool installerBusy = false)
    {
        var dir = Directory.CreateTempSubdirectory("appmon-turn-").FullName;
        try
        {
            var settings = new AgentSettings { StateDirectory = dir, Apps = [new AppPolicy { AppId = "app", DisplayName = "App", Source = UpdateSource.Web, Context = InstallContext.System }] };
            var u = new PendingUpdate
            {
                AppId = "app", DisplayName = "App", Context = InstallContext.System, Source = UpdateSource.Web, InstalledVersion = "1.0", AvailableVersion = "2.0",
                State = UpdateState.Scheduled, InstallRequested = true, FirstDetectedUtc = DateTimeOffset.UtcNow.AddDays(-3),
            };
            configure(u);
            var store = new StateStore(NullLogger<StateStore>.Instance);
            var state = new ServiceState();
            state.Updates[u.Key] = u;
            store.Save(settings, state);

            var reader = new RegistryConfigurationReader(NullLogger<RegistryConfigurationReader>.Instance, catalog: null, Microsoft.Win32.Registry.CurrentUser);
            var provider = new SettingsProvider(reader, NullLogger<SettingsProvider>.Instance) { Overrides = _ => settings };
            var pipe = new PipeServer(NullLogger<PipeServer>.Instance, "appmon-test-" + Guid.NewGuid().ToString("N"));
            await using var coordinator = new UpdateCoordinator(NullLogger<UpdateCoordinator>.Instance, NullLoggerFactory.Instance, provider, store, pipe,
                new InstalledAppScanner(NullLogger<InstalledAppScanner>.Instance), new TrayLauncher(NullLogger<TrayLauncher>.Instance, pipe),
                new PrerequisiteManager(NullLogger<PrerequisiteManager>.Instance)) { WindowsInstallerBusy = () => installerBusy, WindowsInstallerDelay = (_, _) => Task.CompletedTask };
            coordinator.LoadStateForCli();
            coordinator.AgentUpdateCheckSettled();

            await coordinator.EvaluatePoliciesAsync(CancellationToken.None);
            // The turn runs on its own task; generous, for a build agent with two processors.
            for (var i = 0; i < 600; i++)
            {
                var now = Assert.Single(coordinator.TrackedUpdates());
                // Not before the turn is over: it saves the state once more after the result shows.
                if (done(now) && !coordinator.InstallTurnsPending) return now.Clone();
                await Task.Delay(100, CancellationToken.None);
            }
            throw new TimeoutException($"The turn did not end; the update is {coordinator.TrackedUpdates().Single().State}");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task The_turn_ends_what_ran_at_the_click()
    {
        if (CannotBlockHere) return;
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        using var app = ThrowAwayProcess.Start(folder.Path, name);

        await RunTurnAsync(u => { u.ProcessNames = [name]; u.ForceCloseRequestedUtc = DateTimeOffset.UtcNow; }, u => u.State == UpdateState.Failed);

        Assert.False(app.IsRunning); // and the install, which has nothing to download, failed after that
    }

    /// <summary>
    /// While the application is removed (<see cref="PendingUpdate.ReinstallOwed"/>) only the executables an installer named are
    /// in the way. What is closed is what was asked about: a process that merely has the application's name keeps running.
    /// </summary>
    [Fact]
    public async Task The_turn_of_an_owed_reinstall_ends_only_what_is_in_its_way()
    {
        if (CannotBlockHere) return;
        using var folder = new ThrowAwayProcess.Folder();
        string named = ThrowAwayProcess.UniqueName(), inUse = ThrowAwayProcess.UniqueName();
        using var sameName = ThrowAwayProcess.Start(folder.Path, named);
        using var blocking = ThrowAwayProcess.Start(folder.Path, inUse);
        var path = Path.Combine(folder.Path, inUse + ".exe");

        await RunTurnAsync(u =>
        {
            u.ProcessNames = [named, path];
            u.InUseProcessPaths = [path];
            u.ReinstallOwed = new OwedReinstall { WingetId = "App.App", SinceUtc = DateTimeOffset.UtcNow.AddHours(-1), AsOfUtc = DateTimeOffset.UtcNow.AddHours(-1) };
            u.ForceCloseRequestedUtc = DateTimeOffset.UtcNow;
        }, u => u.State == UpdateState.Failed);

        Assert.False(blocking.IsRunning);
        Assert.True(sameName.IsRunning);
    }

    [Fact]
    public async Task The_turn_asks_about_an_application_reopened_after_the_click_and_leaves_it_running()
    {
        if (CannotBlockHere) return;
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        var click = DateTimeOffset.UtcNow.AddMinutes(-5);
        using var reopened = ThrowAwayProcess.Start(folder.Path, name);

        var after = await RunTurnAsync(u => { u.ProcessNames = [name]; u.ForceCloseRequestedUtc = click; }, u => u.State != UpdateState.Scheduled);

        Assert.True(reopened.IsRunning);
        Assert.Equal(UpdateState.WaitingForClose, after.State);
        Assert.Null(after.ForceCloseRequestedUtc);
        Assert.NotNull(after.CloseAskedAgainUtc);
        Assert.True(after.InstallRequested);
        Assert.Equal(0, after.FailureCount);
    }

    /// <summary>No tray agent is connected here, so nobody hears that the application is to be closed, and when.</summary>
    [Fact]
    public async Task A_forced_close_that_could_not_be_announced_does_not_count_down()
    {
        if (CannotBlockHere) return;
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        using var app = ThrowAwayProcess.Start(folder.Path, name);

        var after = await RunTurnAsync(u =>
        {
            u.ProcessNames = [name];
            u.Mandatory = u.ForceCloseAtDeadline = true;
            u.DeadlineUtc = DateTimeOffset.UtcNow.AddDays(-1);
            u.CloseGracePeriodMinutes = 15;
        }, u => u.State == UpdateState.WaitingForClose);

        Assert.Null(after.ForceCloseAtUtc);
        Assert.True(app.IsRunning);
    }

    [Fact]
    public async Task The_turn_gives_up_on_what_starts_again_after_every_close_without_ending_it()
    {
        if (CannotBlockHere) return;
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        var click = DateTimeOffset.UtcNow.AddMinutes(-5);
        using var restarted = ThrowAwayProcess.Start(folder.Path, name);

        var after = await RunTurnAsync(u => { u.ProcessNames = [name]; u.ForceCloseRequestedUtc = click; u.CloseAskedAgainUtc = click.AddMinutes(-1); },
            u => u.State != UpdateState.Scheduled);

        Assert.True(restarted.IsRunning);
        Assert.Equal(UpdateState.Failed, after.State);
        Assert.Contains(name, after.LastError);
        Assert.Contains("started again", after.LastError);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(25, true)]
    public async Task A_windows_installer_that_stays_busy_is_a_failure_only_after_a_day(int hours, bool failed)
    {
        var after = await RunTurnAsync(u =>
        {
            u.InstallerBusyRefusals = PolicyEngine.MaxInstallerBusyHolds;
            u.InstallerBusySinceUtc = DateTimeOffset.UtcNow.AddHours(-hours);
        }, u => u.State != UpdateState.Scheduled, installerBusy: true);

        Assert.Equal(failed ? UpdateState.Failed : UpdateState.Available, after.State);
        Assert.Equal(failed ? 1 : 0, after.FailureCount);
        Assert.Equal(failed ? 0 : PolicyEngine.MaxInstallerBusyHolds + 1, after.InstallerBusyRefusals);
        if (failed) Assert.StartsWith("Windows Installer was in use by another installation at each of the last 7 attempts, over 25 hours", after.LastError);
        else Assert.Null(after.LastError);
    }
}
