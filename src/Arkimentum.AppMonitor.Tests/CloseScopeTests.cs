using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Native;
using Arkimentum.AppMonitor.Service.Policy;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// What "Close apps and update" may end: the processes the update waits for and nothing that merely shares their name, and
/// only those that ran when the user clicked. An application opened again afterwards is asked about.
/// </summary>
public sealed class CloseScopeTests
{
    private static readonly DateTimeOffset Click = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Turn = Click.AddMinutes(12);

    private static BlockingProcessInfo Info(int pid, DateTimeOffset? started, int? parent = null) =>
        new() { ProcessName = "chrome", ProcessId = pid, SessionId = 1, StartedUtc = started, ParentProcessId = parent };

    private static readonly BlockingProcessInfo[] Before = [Info(10, Click.AddHours(-1))];
    private static readonly BlockingProcessInfo[] Reopened = [Info(20, Click.AddMinutes(3))];

    private static PendingUpdate Update(Action<PendingUpdate>? configure = null)
    {
        var u = new PendingUpdate
        {
            AppId = "chrome", DisplayName = "Google Chrome", InstalledVersion = "1.0", AvailableVersion = "2.0", Source = UpdateSource.Winget,
            Context = InstallContext.System, State = UpdateState.Scheduled, InstallRequested = true, FirstDetectedUtc = Click.AddDays(-2),
            ProcessNames = ["chrome"], CloseGracePeriodMinutes = 15,
        };
        configure?.Invoke(u);
        return u;
    }

    private static PendingUpdate Clicked(Action<PendingUpdate>? configure = null) =>
        Update(u => { PolicyEngine.RequestForcedClose(u, Click.AddSeconds(31), Click); configure?.Invoke(u); });

    // ---------------------------------------------------------------- by path, not by name

    [Fact]
    public async Task Closing_one_products_program_leaves_another_of_the_same_name_alone()
    {
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        using var git = ThrowAwayProcess.Start(Path.Combine(folder.Path, "Git"), name);
        using var msys = ThrowAwayProcess.Start(Path.Combine(folder.Path, "MSYS2"), name);

        var ignored = await ProcessHelper.CloseAsync([git.Path], ThrowAwayProcess.Session, TimeSpan.Zero, force: false, CancellationToken.None);
        Assert.True(git.IsRunning);
        Assert.Equal([git.Path], ignored, StringComparer.OrdinalIgnoreCase);

        // What the tray did with the answer: close by force what ignored the request.
        var left = await ProcessHelper.CloseAsync(ignored, ThrowAwayProcess.Session, TimeSpan.Zero, force: true, CancellationToken.None);

        Assert.False(git.IsRunning);
        Assert.True(msys.IsRunning);
        Assert.Empty(left);
    }

    [Fact]
    public async Task One_call_asks_and_then_ends_only_what_matched_and_says_what_ignored_it()
    {
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        using var git = ThrowAwayProcess.Start(Path.Combine(folder.Path, "Git"), name);
        using var msys = ThrowAwayProcess.Start(Path.Combine(folder.Path, "MSYS2"), name);
        IReadOnlyList<string>? forced = null;

        var left = await ProcessHelper.CloseAsync([git.Path], ThrowAwayProcess.Session, TimeSpan.Zero, force: true, CancellationToken.None,
            startedBy: DateTimeOffset.UtcNow.AddSeconds(5), forcing: x => forced = x);

        Assert.False(git.IsRunning);
        Assert.True(msys.IsRunning);
        Assert.Equal([git.Path], forced!, StringComparer.OrdinalIgnoreCase);
        Assert.Empty(left);
    }

    [Fact]
    public async Task What_started_after_the_click_is_neither_asked_nor_ended()
    {
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        var click = DateTimeOffset.UtcNow.AddSeconds(-5);
        using var reopened = ThrowAwayProcess.Start(folder.Path, name);

        Assert.Empty(await ProcessHelper.CloseAsync([name], ThrowAwayProcess.Session, TimeSpan.Zero, force: true, CancellationToken.None, startedBy: click));
        Assert.True(reopened.IsRunning);

        var outcome = await ProcessHelper.KillAsync([name], ThrowAwayProcess.Session, TimeSpan.Zero, CancellationToken.None, startedBy: click);
        Assert.True(reopened.IsRunning);
        Assert.Empty(outcome.Killed);
        Assert.Equal(reopened.Id, Assert.Single(outcome.Restarted).ProcessId);
        Assert.False(outcome.Cleared); // the install must not run beside it

        // Deadline enforcement has no click and ends it, as ever.
        outcome = await ProcessHelper.KillAsync([name], ThrowAwayProcess.Session, TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.True(outcome.Cleared);
        Assert.Equal(reopened.Id, Assert.Single(outcome.Killed).ProcessId);
        Assert.False(reopened.IsRunning);
    }

    [Fact]
    public void The_start_time_and_the_parent_of_a_blocking_process_are_read()
    {
        using var folder = new ThrowAwayProcess.Folder();
        var name = ThrowAwayProcess.UniqueName();
        var before = DateTimeOffset.UtcNow;
        using var p = ThrowAwayProcess.Start(folder.Path, name);

        var info = Assert.Single(ProcessHelper.GetRunningDetails([name], ThrowAwayProcess.Session));

        Assert.NotNull(info.StartedUtc);
        Assert.InRange(info.StartedUtc.Value, before.AddSeconds(-2), DateTimeOffset.UtcNow.AddSeconds(2));
        Assert.Equal(Environment.ProcessId, info.ParentProcessId);
    }

    // ---------------------------------------------------------------- what a click covers

    [Fact]
    public void A_click_covers_what_ran_and_not_what_was_started_since_or_cannot_be_told()
    {
        var unreadable = Info(30, null);
        Assert.Empty(CloseRequestScope.NotCovered(Before, Click));
        Assert.Empty(CloseRequestScope.NotCovered([Info(11, Click)], Click));
        Assert.Equal([.. Reopened, unreadable], CloseRequestScope.NotCovered([.. Before, .. Reopened, unreadable], Click));
    }

    [Fact]
    public void The_processes_an_application_that_ran_keeps_starting_belong_to_it()
    {
        // Another user's browser, which the tray cannot close, opens tabs: children and grandchildren of the one that ran.
        var tab = Info(40, Click.AddMinutes(1), parent: 10);
        var tabsChild = Info(41, Click.AddMinutes(2), parent: 40);
        Assert.Empty(CloseRequestScope.NotCovered([tabsChild, tab, .. Before], Click));

        // The parent's pid was used again: it started after its "child". And one whose parent is not among them.
        var reusedParent = Info(50, Click.AddMinutes(1), parent: 51);
        var reuser = Info(51, Click.AddMinutes(4), parent: 10);
        Assert.Equal([reusedParent], CloseRequestScope.NotCovered([.. Before, reusedParent, reuser], Click));
        Assert.Single(CloseRequestScope.NotCovered([Info(60, Click.AddMinutes(1), parent: 999)], Click));
        Assert.Single(CloseRequestScope.NotCovered([Info(61, null, parent: 10), .. Before], Click));
    }

    // ---------------------------------------------------------------- at the install turn

    [Fact]
    public void An_application_reopened_while_the_install_waited_is_asked_about_and_not_closed()
    {
        var u = Clicked();
        Assert.Equal(TurnAction.CloseAndInstall, PolicyEngine.DecideAtTurn(u, Turn, Before, anotherInstallReady: false));

        Assert.Equal(TurnAction.PromptClose, PolicyEngine.DecideAtTurn(u, Turn, Reopened, anotherInstallReady: false));
        Assert.Equal(TurnAction.PromptClose, PolicyEngine.DecideAtTurn(u, Turn, [.. Before, .. Reopened], anotherInstallReady: false));
        Assert.Equal(TurnAction.Yield, PolicyEngine.DecideAtTurn(u, Turn, Reopened, anotherInstallReady: true));
        Assert.Equal(TurnAction.PromptClose, PolicyEngine.DecideAtTurn(u, Turn, [Info(30, null)], anotherInstallReady: false));
        Assert.False(PolicyEngine.IsReadyToInstall(u, Turn, Reopened)); // it holds nobody up: it will only ask
    }

    [Fact]
    public void Being_asked_again_ends_the_old_answer_and_a_new_one_covers_the_reopened_application()
    {
        var u = Clicked();
        PolicyEngine.MarkWaitingForClose(u, ["chrome"], Turn, scheduleForcedClose: true, Reopened);

        Assert.Null(u.ForceCloseRequestedUtc);
        Assert.Equal(Turn, u.CloseAskedAgainUtc);
        Assert.Equal(TurnAction.PromptClose, PolicyEngine.DecideAtTurn(u, Turn, Before, anotherInstallReady: false));

        PolicyEngine.RequestInstall(u);
        PolicyEngine.RequestForcedClose(u, Turn.AddMinutes(1));
        Assert.Equal(TurnAction.CloseAndInstall, PolicyEngine.DecideAtTurn(u, Turn.AddMinutes(1), Reopened, anotherInstallReady: false));
    }

    [Fact]
    public void A_click_that_comes_in_while_the_user_is_being_asked_is_kept()
    {
        var u = Update();
        PolicyEngine.RequestForcedClose(u, Turn.AddMilliseconds(50));
        PolicyEngine.MarkWaitingForClose(u, ["chrome"], Turn, scheduleForcedClose: true, Reopened);
        Assert.Equal(Turn.AddMilliseconds(50), u.ForceCloseRequestedUtc);
    }

    [Fact]
    public void Something_that_restarts_itself_after_every_close_ends_in_a_failure_not_in_endless_questions()
    {
        var u = Clicked();
        PolicyEngine.MarkWaitingForClose(u, ["chrome"], Turn, scheduleForcedClose: true, Reopened);
        PolicyEngine.RequestInstall(u);
        PolicyEngine.RequestForcedClose(u, Turn.AddMinutes(2), Turn.AddMinutes(1));

        BlockingProcessInfo[] restarted = [Info(70, Turn.AddMinutes(1).AddSeconds(2))];
        Assert.Equal(TurnAction.StartedAgain, PolicyEngine.DecideAtTurn(u, Turn.AddMinutes(2), restarted, anotherInstallReady: false));

        // The next attempt starts afresh: the question from before the failure no longer counts.
        PolicyEngine.MarkFailed(u, "started again", Turn.AddMinutes(2));
        PolicyEngine.RequestInstall(u);
        PolicyEngine.RequestForcedClose(u, Turn.AddMinutes(5));
        Assert.Equal(TurnAction.PromptClose, PolicyEngine.DecideAtTurn(u, Turn.AddMinutes(6), [Info(71, Turn.AddMinutes(5).AddSeconds(2))], anotherInstallReady: false));
    }

    [Fact]
    public void Being_asked_for_any_other_reason_does_not_count_as_asked_again()
    {
        var never = Update();
        PolicyEngine.MarkWaitingForClose(never, ["chrome"], Turn, scheduleForcedClose: true, Reopened);
        Assert.Null(never.CloseAskedAgainUtc);

        var covered = Clicked();
        PolicyEngine.MarkWaitingForClose(covered, ["chrome"], Turn, scheduleForcedClose: true, Before);
        Assert.Null(covered.CloseAskedAgainUtc);
        Assert.Null(covered.ForceCloseRequestedUtc);
    }

    [Fact]
    public void The_deadline_countdown_covers_reopened_applications_as_before_and_ends_the_asking_itself()
    {
        void Overdue(PendingUpdate x)
        {
            x.Mandatory = x.ForceCloseAtDeadline = true;
            x.DeadlineUtc = Click.AddHours(-1);
        }

        var elapsed = Clicked(x => { Overdue(x); x.ForceCloseAtUtc = Turn.AddMinutes(-1); });
        Assert.False(PolicyEngine.CloseRequestCovers(elapsed, Turn, Reopened));
        Assert.Equal(TurnAction.CloseAndInstall, PolicyEngine.DecideAtTurn(elapsed, Turn, Reopened, anotherInstallReady: false));

        var running = Clicked(x => { Overdue(x); x.ForceCloseAtUtc = Turn.AddMinutes(5); x.CloseAskedAgainUtc = Click.AddMinutes(-1); });
        Assert.Equal(TurnAction.PromptClose, PolicyEngine.DecideAtTurn(running, Turn, Reopened, anotherInstallReady: false));
        PolicyEngine.MarkWaitingForClose(running, ["chrome"], Turn, scheduleForcedClose: true, Reopened);
        Assert.Equal(Turn.AddMinutes(5), running.ForceCloseAtUtc); // asking again does not move the announced time
    }

    // ---------------------------------------------------------------- the time of the click

    [Fact]
    public void The_click_counts_from_when_it_was_made_and_never_from_later_than_it_arrived()
    {
        var u = Update();
        PolicyEngine.RequestForcedClose(u, Click.AddSeconds(31), Click);
        Assert.Equal(Click, u.ForceCloseRequestedUtc);
        PolicyEngine.RequestForcedClose(u, Click, Click.AddHours(5));
        Assert.Equal(Click, u.ForceCloseRequestedUtc);
        PolicyEngine.RequestForcedClose(u, Click.AddSeconds(40)); // an older tray says nothing
        Assert.Equal(Click.AddSeconds(40), u.ForceCloseRequestedUtc);
    }

    [Fact]
    public void A_clock_set_back_since_the_click_voids_it_for_good()
    {
        var u = Clicked();
        var afterwards = Click.AddMinutes(-10);
        Assert.False(PolicyEngine.HasForceCloseRequest(u, afterwards));
        Assert.Equal(TurnAction.PromptClose, PolicyEngine.DecideAtTurn(u, afterwards, Before, anotherInstallReady: false));

        Assert.False(PolicyEngine.ClearStaleForceClose(u, Turn));
        Assert.True(PolicyEngine.ClearStaleForceClose(u, afterwards));
        Assert.False(PolicyEngine.HasForceCloseRequest(u, Turn));
    }

    [Fact]
    public void The_new_fields_travel_and_may_be_missing()
    {
        var sent = new InstallNowMessage { UpdateKey = "k", CloseBlockingProcesses = true, CloseRequestedUtc = Click };
        Assert.Equal(Click, Assert.IsType<InstallNowMessage>(IpcJson.Deserialize(IpcJson.Serialize(sent))).CloseRequestedUtc);

        var older = Assert.IsType<InstallNowMessage>(IpcJson.Deserialize("""{"$type":"installNow","updateKey":"k","closeBlockingProcesses":true}"""));
        Assert.True(older.CloseBlockingProcesses);
        Assert.Null(older.CloseRequestedUtc);

        var state = System.Text.Json.JsonSerializer.Deserialize<PendingUpdate>("""{"AppId":"a","BlockingDetails":[{"ProcessName":"x","ProcessId":1}]}""")!;
        Assert.Null(state.CloseAskedAgainUtc);
        Assert.Null(state.InstallerBusySinceUtc);
        Assert.Equal(0, state.InstallerBusyRefusals);
        Assert.Null(state.BlockingDetails.Single().StartedUtc);
    }
}
