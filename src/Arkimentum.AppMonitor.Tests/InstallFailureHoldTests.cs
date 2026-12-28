using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Native;
using Arkimentum.AppMonitor.Service.Policy;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// What the service does with the classified failures of November 2026 (see <see cref="InstallFailureClassificationTests"/>):
/// a network refusal and an installer refusing beside processes in use are holds, not failures; a failing uninstaller of the
/// installed version is a failure that is not retried automatically and stays out of "Update all".
/// </summary>
public class InstallFailureHoldTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 18, 5, 0, 0, TimeSpan.Zero);

    /// <summary>What blocks the update: running since long before any click in these tests.</summary>
    private static readonly BlockingProcessInfo[] Running = [new() { ProcessName = "app", ProcessId = 100, SessionId = 1, StartedUtc = T0.AddDays(-9) }];
    private static readonly TimeSpan Interval = TimeSpan.FromHours(4);

    private static readonly AppPolicy Chrome = new() { AppId = "chrome", DisplayName = "Google Chrome", WingetId = "Google.Chrome", AutoInstall = true, ProcessNames = ["chrome"] };

    private static ScanOutcome Scan(string available = "158.0.8127.37", string installed = "157.0.8103.79", AppPolicy? policy = null) => new(new UpdateCheckResult
    {
        AppId = "chrome",
        Source = UpdateSource.Winget,
        IsInstalled = true,
        InstalledVersion = installed,
        AvailableVersion = available,
        UpdateAvailable = true,
        WingetId = "Google.Chrome",
        ResolvedContext = InstallContext.System,
    }, policy ?? Chrome, InstallContext.System, null);

    private static (Dictionary<string, PendingUpdate> State, PendingUpdate Update) Tracked(AppPolicy? policy = null)
    {
        var state = new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase);
        var outcome = Scan(policy: policy);
        PolicyEngine.Merge(state, [outcome], new HashSet<string> { outcome.Key }, T0);
        return (state, state.Values.Single());
    }

    private static void Rescan(Dictionary<string, PendingUpdate> state, DateTimeOffset at, string available = "158.0.8127.37", string installed = "157.0.8103.79")
    {
        var outcome = Scan(available, installed);
        PolicyEngine.Merge(state, [outcome], new HashSet<string> { outcome.Key }, at);
    }

    private const string Offline = "The network was unavailable, so the installer could not be downloaded (0x80072EE7, the server name could not be resolved; winget exit 0x80072EE7).";

    // ---------------------------------------------------------------- network

    [Fact]
    public void A_network_refusal_is_not_a_failure()
    {
        var (_, u) = Tracked();
        PolicyEngine.MarkInstalling(u, T0.AddMinutes(1));

        var at = T0.AddMinutes(2);
        PolicyEngine.MarkNetworkUnavailable(u, Offline, at);

        Assert.Equal(UpdateState.Available, u.State);
        Assert.Equal(0, u.FailureCount);
        Assert.Null(u.FailedAtUtc);
        Assert.Equal(Offline, u.LastError);
        Assert.Equal(at + PolicyEngine.NetworkRetryDelay, u.NetworkRetryUtc);
        Assert.Equal(at, u.NetworkUnavailableSinceUtc);
        Assert.Equal(1, u.NetworkRefusals);
        Assert.Null(u.InstallStartedUtc);
    }

    [Fact]
    public void Nothing_installs_or_prompts_before_the_retry_time()
    {
        var (_, u) = Tracked();
        var at = T0.AddMinutes(2);
        PolicyEngine.MarkNetworkUnavailable(u, Offline, at);

        Assert.Equal(PolicyActionKind.None, PolicyEngine.Decide(u, at.AddMinutes(29), Interval, false).Kind);
        Assert.Equal(PolicyActionKind.None, PolicyEngine.Decide(u, at.AddMinutes(29), Interval, blockingProcessesRunning: true).Kind);
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, at + PolicyEngine.NetworkRetryDelay, Interval, false).Kind);
    }

    [Fact]
    public void Update_tries_again_at_once_and_a_newer_version_clears_the_hold()
    {
        var (state, u) = Tracked();
        PolicyEngine.MarkNetworkUnavailable(u, Offline, T0.AddMinutes(2));
        PolicyEngine.RequestInstall(u, T0.AddMinutes(3));
        Assert.Null(u.NetworkRetryUtc);
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, T0.AddMinutes(3), Interval, false).Kind);

        PolicyEngine.MarkNetworkUnavailable(u, Offline, T0.AddMinutes(4));
        Rescan(state, T0.AddMinutes(5));
        Assert.NotNull(u.NetworkRetryUtc); // same version: still held
        Rescan(state, T0.AddMinutes(6), available: "158.0.8127.89");
        Assert.Null(u.NetworkRetryUtc);
        Assert.Equal(0, u.NetworkRefusals);
    }

    [Fact]
    public void Network_refusals_used_to_burn_the_retries_and_no_longer_do()
    {
        // Chrome, Acrobat Reader and Firefox on H-PARALLELSVM each failed exactly three times and then stopped.
        var (state, u) = Tracked();
        var at = T0;
        for (var i = 0; i < 5; i++)
        {
            at = at.AddMinutes(31);
            PolicyEngine.MarkInstalling(u, at);
            PolicyEngine.MarkNetworkUnavailable(u, Offline, at.AddSeconds(10));
            Rescan(state, at.AddMinutes(1));
        }

        Assert.Equal(0, u.FailureCount);
        Assert.Equal(UpdateState.Available, u.State);
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, at.AddMinutes(31), Interval, false).Kind);
    }

    [Fact]
    public void A_network_that_stays_away_for_long_is_a_failure_after_all()
    {
        var (_, u) = Tracked();
        for (var i = 0; i < PolicyEngine.MaxNetworkHolds; i++)
        {
            Assert.True(PolicyEngine.HoldsForNetwork(u, T0.AddHours(i)));
            PolicyEngine.MarkNetworkUnavailable(u, Offline, T0.AddHours(i));
        }

        // Six refusals, but within a day: a sleeping VM that came back for a few hours is still held.
        Assert.True(PolicyEngine.HoldsForNetwork(u, T0.AddHours(23)));
        // A day after the first: reported.
        Assert.False(PolicyEngine.HoldsForNetwork(u, T0 + PolicyEngine.NetworkHoldLimit));

        PolicyEngine.MarkFailed(u, Offline, T0.AddHours(24));
        Assert.Equal(1, u.FailureCount);
        Assert.Equal(0, u.NetworkRefusals);
        Assert.Null(u.NetworkUnavailableSinceUtc);
    }

    [Fact]
    public void A_long_sleep_does_not_fail_the_first_attempt_after_it()
    {
        var (_, u) = Tracked();
        PolicyEngine.MarkNetworkUnavailable(u, Offline, T0);

        Assert.True(PolicyEngine.HoldsForNetwork(u, T0.AddDays(3)));
    }

    [Fact]
    public void A_success_ends_the_run_of_refusals()
    {
        var (_, u) = Tracked();
        PolicyEngine.MarkNetworkUnavailable(u, Offline, T0);
        PolicyEngine.MarkInstalled(u, InstallResult.Ok() with { InstalledVersion = "158.0.8127.37" }, T0.AddHours(1));

        Assert.Equal(0, u.NetworkRefusals);
        Assert.Null(u.NetworkUnavailableSinceUtc);
        Assert.Null(u.NetworkRetryUtc);
    }

    // ---------------------------------------------------------------- processes in use (Git)

    private static readonly AppPolicy Git = new() { AppId = "chrome", DisplayName = "Git", WingetId = "Git.Git", AutoInstall = true, ProcessNames = ["git-bash", "git", "bash"] };
    private const string Grep = @"C:\Program Files\Git\usr\bin\grep.exe";
    private const string Tail = @"C:\Program Files\Git\usr\bin\tail.exe";
    private const string InUse = "The installer of Git stopped because grep, cut and tail were running and using its files (installer exit 1); nothing was installed.";

    [Fact]
    public void A_refusal_for_processes_in_use_is_not_a_failure_and_they_join_the_process_names()
    {
        var (_, u) = Tracked(Git);
        PolicyEngine.MarkInstalling(u, T0.AddMinutes(1));

        var at = T0.AddMinutes(2);
        PolicyEngine.MarkProcessesInUse(u, [Grep, Tail], InUse, at);

        Assert.Equal(UpdateState.Available, u.State);
        Assert.Equal(0, u.FailureCount);
        Assert.Equal(InUse, u.LastError);
        Assert.Equal(["git-bash", "git", "bash", Grep, Tail], u.ProcessNames);
        Assert.Equal([Grep, Tail], u.InUseProcessPaths);
        Assert.Equal(at + PolicyEngine.ProcessesInUseRetryDelay, u.InUseRetryUtc);
        Assert.Equal(1, u.InUseRefusals);
    }

    [Fact]
    public void While_they_run_the_user_is_asked_and_while_they_do_not_the_install_waits_a_little()
    {
        var (_, u) = Tracked(Git);
        var at = T0.AddMinutes(2);
        PolicyEngine.MarkProcessesInUse(u, [Grep], InUse, at);

        Assert.Equal(PolicyActionKind.PromptClose, PolicyEngine.Decide(u, at.AddMinutes(1), Interval, blockingProcessesRunning: true).Kind);
        Assert.Equal(PolicyActionKind.None, PolicyEngine.Decide(u, at.AddMinutes(1), Interval, blockingProcessesRunning: false).Kind);
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, at + PolicyEngine.ProcessesInUseRetryDelay, Interval, false).Kind);
    }

    [Fact]
    public void Once_the_user_was_asked_and_closed_them_the_install_goes_ahead_at_once()
    {
        var (_, u) = Tracked(Git);
        var at = T0.AddMinutes(2);
        PolicyEngine.MarkProcessesInUse(u, [Grep], InUse, at);
        PolicyEngine.MarkWaitingForClose(u, ["grep"], at.AddMinutes(1), scheduleForcedClose: true);

        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, at.AddMinutes(2), Interval, blockingProcessesRunning: false).Kind);
    }

    [Fact]
    public void A_newer_version_takes_the_holds_reason_with_it()
    {
        var (state, u) = Tracked();
        PolicyEngine.MarkNetworkUnavailable(u, Offline, T0.AddMinutes(1));
        Rescan(state, T0.AddMinutes(2), available: "158.0.8127.89");
        Assert.Null(u.LastError);

        var (gitState, g) = Tracked(Git);
        PolicyEngine.MarkProcessesInUse(g, [Grep], InUse, T0.AddMinutes(1));
        PolicyEngine.Merge(gitState, [Scan(available: "158.0.8127.89", policy: Git)], new HashSet<string> { g.Key }, T0.AddMinutes(2));
        Assert.Null(g.LastError);
    }

    [Fact]
    public void A_close_apps_and_update_for_other_processes_does_not_cover_them()
    {
        var (_, u) = Tracked(Git);
        PolicyEngine.RequestInstall(u, T0);
        PolicyEngine.RequestForcedClose(u, T0);
        PolicyEngine.MarkProcessesInUse(u, [Grep], InUse, T0.AddMinutes(1));

        Assert.Null(u.ForceCloseRequestedUtc);
        Assert.True(u.InstallRequested);
        Assert.Equal(TurnAction.PromptClose, PolicyEngine.DecideAtTurn(u, T0.AddMinutes(2), Running, anotherInstallReady: false));
    }

    [Fact]
    public void A_scan_keeps_the_learned_processes_and_a_newer_version_drops_them()
    {
        var state = new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase);
        var first = Scan(policy: Git);
        PolicyEngine.Merge(state, [first], new HashSet<string> { first.Key }, T0);
        var u = state.Values.Single();
        PolicyEngine.MarkProcessesInUse(u, [Grep], InUse, T0.AddMinutes(1));

        PolicyEngine.Merge(state, [Scan(policy: Git)], new HashSet<string> { first.Key }, T0.AddMinutes(2));
        Assert.Contains(Grep, u.ProcessNames);

        PolicyEngine.Merge(state, [Scan(available: "158.0.8127.89", policy: Git)], new HashSet<string> { first.Key }, T0.AddMinutes(3));
        Assert.DoesNotContain(Grep, u.ProcessNames);
        Assert.Empty(u.InUseProcessPaths);
        Assert.Null(u.InUseRetryUtc);
    }

    [Fact]
    public void Refusals_the_turn_never_sees_become_a_failure()
    {
        var (_, u) = Tracked(Git);
        for (var i = 0; i < PolicyEngine.MaxProcessesInUseHolds; i++)
        {
            Assert.True(PolicyEngine.HoldsForProcessesInUse(u));
            PolicyEngine.MarkProcessesInUse(u, [], InUse, T0.AddMinutes(10 * i));
        }
        Assert.False(PolicyEngine.HoldsForProcessesInUse(u));
    }

    [Fact]
    public void An_installed_update_forgets_the_processes()
    {
        var (_, u) = Tracked(Git);
        PolicyEngine.MarkProcessesInUse(u, [Grep], InUse, T0);
        PolicyEngine.MarkInstalled(u, InstallResult.Ok(), T0.AddMinutes(20));

        Assert.DoesNotContain(Grep, u.ProcessNames);
        Assert.Empty(u.InUseProcessPaths);
        Assert.Equal(0, u.InUseRefusals);
    }

    // ---------------------------------------------------------------- Windows ADK: the uninstaller of the installed version

    private static readonly AppPolicy Adk = new() { AppId = "chrome", DisplayName = "Windows Assessment and Deployment Kit", WingetId = "Microsoft.WindowsADK", AutoInstall = true };
    private const string AdkError = "The uninstaller of the installed 10.1.28000.1 of Windows Assessment and Deployment Kit fails (exit 0x80091007) ...";

    private static (Dictionary<string, PendingUpdate> State, PendingUpdate Update) FailedAdk(DateTimeOffset at)
    {
        var state = new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase);
        var outcome = Scan("10.1.28000.3481", "10.1.28000.1", Adk);
        PolicyEngine.Merge(state, [outcome], new HashSet<string> { outcome.Key }, T0);
        var u = state.Values.Single();
        PolicyEngine.MarkInstalling(u, at);
        PolicyEngine.MarkFailed(u, AdkError, at);
        PolicyEngine.MarkPreviousUninstallFailed(u);
        return (state, u);
    }

    [Fact]
    public void A_failing_uninstaller_is_a_failure_that_is_not_retried_automatically()
    {
        var (state, u) = FailedAdk(T0.AddMinutes(1));

        Assert.Equal(UpdateState.Failed, u.State);
        Assert.Equal(1, u.FailureCount);
        Assert.Equal("10.1.28000.1", u.UninstallFailedVersion);
        Assert.True(u.NeedsManualUninstall());

        // Ten identical failures on H-PARALLELSVM; now the next scans leave it failed.
        PolicyEngine.Merge(state, [Scan("10.1.28000.3481", "10.1.28000.1", Adk)], new HashSet<string> { u.Key }, T0.AddHours(2));
        PolicyEngine.Merge(state, [Scan("10.1.28000.3481", "10.1.28000.1", Adk)], new HashSet<string> { u.Key }, T0.AddHours(6));
        Assert.Equal(UpdateState.Failed, u.State);
        Assert.Equal(PolicyActionKind.Notify, PolicyEngine.Decide(u, T0.AddHours(6), Interval, false).Kind);
    }

    [Fact]
    public void A_plain_failure_is_still_retried()
    {
        var state = new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase);
        var outcome = Scan("10.1.28000.3481", "10.1.28000.1", Adk);
        PolicyEngine.Merge(state, [outcome], new HashSet<string> { outcome.Key }, T0);
        var u = state.Values.Single();
        PolicyEngine.MarkFailed(u, "exit 1603", T0.AddMinutes(1));

        PolicyEngine.Merge(state, [outcome], new HashSet<string> { outcome.Key }, T0.AddHours(2));

        Assert.Equal(UpdateState.Available, u.State);
    }

    [Fact]
    public void A_newer_package_gets_one_attempt_and_another_installed_version_ends_the_hold()
    {
        var (state, u) = FailedAdk(T0.AddMinutes(1));
        PolicyEngine.Merge(state, [Scan("10.1.28000.4000", "10.1.28000.1", Adk)], new HashSet<string> { u.Key }, T0.AddHours(1));
        Assert.Equal(UpdateState.Available, u.State);
        Assert.Null(u.UninstallFailedVersion);

        var (_, v) = FailedAdk(T0.AddMinutes(1));
        v.InstalledVersion = "10.1.28000.2";
        Assert.False(v.NeedsManualUninstall());
    }

    [Fact]
    public void The_cards_own_update_still_tries_and_a_success_clears_it()
    {
        var (_, u) = FailedAdk(T0.AddMinutes(1));
        PolicyEngine.RequestInstall(u, T0.AddHours(1));
        Assert.Equal(UpdateState.Scheduled, u.State);
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, T0.AddHours(1), Interval, false).Kind);

        PolicyEngine.MarkInstalled(u, InstallResult.Ok() with { InstalledVersion = "10.1.28000.3481" }, T0.AddHours(2));
        Assert.Null(u.UninstallFailedVersion);
        Assert.False(u.NeedsManualUninstall());
    }

    // ---------------------------------------------------------------- path entries

    [Fact]
    public void A_path_entry_matches_only_that_executable()
    {
        var selector = new ProcessSelector(["chrome.exe", Grep]);

        Assert.Equal(["chrome", Grep], selector.Entries);
        Assert.Equal("chrome", selector.Matches("chrome", () => throw new InvalidOperationException("not asked")));
        Assert.Equal(Grep, selector.Matches("grep", () => @"c:\program files\git\usr\bin\GREP.EXE"));
        Assert.Null(selector.Matches("grep", () => @"C:\msys64\usr\bin\grep.exe"));
        Assert.Null(selector.Matches("grep", () => null));
        Assert.Null(selector.Matches("tail", () => Tail));
    }

    [Fact]
    public void A_close_request_carries_the_qualified_entries()
    {
        Assert.Equal(["git", Grep], ProcessSelector.Qualify(["git", "grep"], ["git", "bash", Grep]));
        Assert.Equal(["notepad"], ProcessSelector.Qualify(["notepad.exe"], ["git"]));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Git\usr\bin\grep.exe", true, "grep")]
    [InlineData(@"\\server\share\tool.exe", true, "tool")]
    [InlineData("grep", false, "grep")]
    [InlineData("grep.exe", false, "grep")]
    [InlineData(@"bin\grep.exe", false, @"bin\grep")]
    public void Path_entries_are_full_paths(string entry, bool isPath, string display)
    {
        Assert.Equal(isPath, ProcessSelector.IsPathEntry(entry));
        Assert.Equal(display, ProcessSelector.DisplayName(entry));
    }

    [Fact]
    public void The_prompt_shows_names_not_paths()
    {
        var u = new PendingUpdate { AppId = "git", ProcessNames = ["git", Grep] };

        Assert.Equal(["git", "grep"], BlockingProcessSummary.NamesFor(u));
    }
}
