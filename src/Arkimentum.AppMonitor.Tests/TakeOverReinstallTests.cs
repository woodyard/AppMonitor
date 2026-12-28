using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;
using Arkimentum.AppMonitor.Service;
using Arkimentum.AppMonitor.Service.Policy;
using Arkimentum.AppMonitor.Tray.Resources;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// The take-over (<c>WingetReplaceOnMismatch</c>) must not cost a device its application: nothing is removed before winget
/// has named the new installer and it was downloaded (an MSIX package: asked for), and an application that is missing after
/// all is on record until it is installed again.
/// </summary>
public sealed class TakeOverReinstallTests : IDisposable
{
    private const string Id = "Vendor.App";
    private const int Mismatch = WingetOutputParser.ExitUpdateInstallTechnologyMismatch;
    private const int NotListed = WingetOutputParser.ExitNoInstalledPackageFound;
    /// <summary>WinINet's "the server name could not be resolved".</summary>
    private const int NoNetwork = unchecked((int)0x80072EE7);

    private static readonly ExecutionContextInfo User = new() { IsSystem = false, SessionId = 1, UserSid = "S-1-5-21-1-2-3-1001" };
    private static readonly DateTimeOffset T0 = new(2027, 1, 4, 8, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Installer = Encoding.UTF8.GetBytes("MZ the new version's installer");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "AppMonitorTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>winget for one application at 1.0 whose 2.0 needs the take-over; every answer can be scripted.</summary>
    private sealed class FakeWinget(string tempRoot)
    {
        public List<string> Calls { get; } = [];
        public string? Listed { get; set; } = "1.0";
        public string InstallerType { get; init; } = "wix";
        public Func<string, ProcessRunResult>? Show { get; init; }
        public ProcessRunResult? Download { get; init; }
        public Func<string, ProcessRunResult>? Uninstall { get; init; }
        public Func<string, ProcessRunResult>? Install { get; set; }
        public string InstalledVersion { get; init; } = "2.0";
        /// <summary>Whether the downloaded installer was in winget's folder when the install ran.</summary>
        public bool InstallFoundTheDownload { get; private set; }

        public static string Hash => Convert.ToHexStringLower(SHA256.HashData(Installer));
        public string Folder => Path.Combine(tempRoot, "defaultState", $"{Id}.2.0");

        public Task<ProcessRunResult> Run(string args, TimeSpan timeout, ExecutionContextInfo context, CancellationToken ct)
        {
            lock (Calls) Calls.Add(args);
            return Task.FromResult(args.Split(' ')[0] switch
            {
                "upgrade" => new ProcessRunResult(Mismatch, "The install technology is different.", ""),
                "show" => Show?.Invoke(args) ?? new ProcessRunResult(0,
                    $"Found App [{Id}]\r\nVersion: 2.0\r\nInstaller:\r\n  Installer Type: {InstallerType}\r\n  Installer Url: https://example.test/app\r\n  Installer SHA256: {Hash}\r\n", ""),
                "download" => Download ?? Downloaded(args),
                "uninstall" => Uninstall?.Invoke(args) ?? Removed(),
                "install" => Installed(args),
                "list" when Listed is null || args.Contains("--details") => new ProcessRunResult(NotListed, "No installed package found matching input criteria.", ""),
                "list" => new ProcessRunResult(0, "Name Id         Version Source\r\n------------------------------\r\n" + $"App  {Id} {Listed}     winget\r\n", ""),
                _ => new ProcessRunResult(1, "", ""),
            });
        }

        private ProcessRunResult Removed() { Listed = null; return new(0, "", ""); }

        private ProcessRunResult Installed(string args)
        {
            InstallFoundTheDownload |= File.Exists(Path.Combine(Folder, Hash));
            var answer = Install?.Invoke(args) ?? new ProcessRunResult(0, "", "");
            if (answer.ExitCode == 0) Listed = InstalledVersion;
            return answer;
        }

        private ProcessRunResult Downloaded(string args)
        {
            const string marker = "--download-directory ";
            var rest = args[(args.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];
            var dir = rest.StartsWith('"') ? rest[1..rest.IndexOf('"', 1)] : rest.Split(' ')[0];
            Directory.CreateDirectory(Folder);
            var file = Path.Combine(dir, "App_2.0.msi");
            File.WriteAllBytes(file, Installer);
            return new(0, $"Installer downloaded: {file}\r\n", "");
        }

        public bool Ran(string verb) => Calls.Any(c => c.StartsWith(verb + " ", StringComparison.Ordinal));
        public int First(string verb) => Calls.FindIndex(c => c.StartsWith(verb + " ", StringComparison.Ordinal));
        public IEnumerable<string> Installs => Calls.Where(c => c.StartsWith("install ", StringComparison.Ordinal));
    }

    private FakeWinget Winget() => new(TempRoot);
    private string TempRoot => Path.Combine(_root, "WinGet");

    private static readonly AppPolicy App = new() { AppId = "app", DisplayName = "App", WingetId = Id, WingetReplaceOnMismatch = true };

    private static PendingUpdate Pending(ExecutionContextInfo c) => new()
    {
        AppId = "app", DisplayName = "App", InstalledVersion = "1.0", AvailableVersion = "2.0", Source = UpdateSource.Winget, Context = c.Context,
        UserSid = c.IsSystem ? null : c.UserSid, WingetId = Id, WingetIdAlternatives = Id, WingetReplaceOnMismatch = true,
    };

    private Task<InstallResult> InstallAsync(FakeWinget winget, ExecutionContextInfo context, PendingUpdate? update = null, List<OwedReinstall?>? told = null,
        Func<Uri, CancellationToken, Task<WingetProvider.InstallerAnswer>>? request = null) =>
        new WingetProvider(NullLogger<WingetProvider>.Instance, new ProviderOptions { ReinstallOwedChanged = o => { told?.Add(o); return Task.CompletedTask; } })
        {
            LookupRunner = winget.Run, InstallRunner = winget.Run, WingetTempRoots = [TempRoot], PrefetchStagingRoot = Path.Combine(_root, "staging"), InstallerRequest = request,
        }.InstallAsync(App, update ?? Pending(context), context, null, CancellationToken.None);

    private static ExecutionContextInfo Context(bool system) => system ? ExecutionContextInfo.System : User;

    // ---------------------------------------------------------------- nothing is removed without an answer

    [Theory]
    [InlineData(true, 1, false)]
    [InlineData(false, 1, false)]
    [InlineData(true, NoNetwork, true)]
    [InlineData(false, NoNetwork, true)]
    public async Task A_show_that_fails_leaves_the_application_and_a_lost_network_is_a_hold(bool system, int exit, bool network)
    {
        var winget = new FakeWinget(TempRoot) { Show = _ => new ProcessRunResult(exit, "", "") };
        var told = new List<OwedReinstall?>();

        var result = await InstallAsync(winget, Context(system), told: told);

        Assert.False(result.Success);
        Assert.Contains("left in place", result.Message);
        Assert.Equal(network, result.NetworkUnavailable);
        Assert.Null(result.ReinstallOwed);
        Assert.False(winget.Ran("uninstall") || winget.Ran("install"));
        Assert.Empty(told);
    }

    // ---------------------------------------------------------------- the replacement is downloaded first

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_installer_is_downloaded_before_the_removal_and_the_install_finds_it(bool system)
    {
        var winget = Winget();
        var told = new List<OwedReinstall?>();

        var result = await InstallAsync(winget, Context(system), told: told);

        Assert.True(result.Success, result.Message);
        Assert.Equal("2.0", result.InstalledVersion);
        Assert.True(winget.First("download") < winget.First("uninstall") && winget.First("uninstall") < winget.First("install"));
        Assert.True(winget.InstallFoundTheDownload);
        var scope = system ? "--scope machine" : "--scope user";
        Assert.Contains(scope, winget.Calls[winget.First("download")]);
        Assert.Contains(scope, Assert.Single(winget.Installs));
        // This winget left the file; the agent does not.
        Assert.False(File.Exists(Path.Combine(winget.Folder, FakeWinget.Hash)));
        // On record before the removal.
        Assert.Equal([new OwedReinstall { WingetId = Id }], told);
    }

    [Theory]
    [InlineData(true, 1, false)]
    [InlineData(false, 1, false)]
    [InlineData(true, NoNetwork, true)]
    public async Task A_download_that_fails_removes_nothing(bool system, int exit, bool network)
    {
        var winget = new FakeWinget(TempRoot) { Download = new ProcessRunResult(exit, "", "") };

        var result = await InstallAsync(winget, Context(system));

        Assert.False(result.Success);
        Assert.Contains("left in place", result.Message);
        Assert.Equal(network, result.NetworkUnavailable);
        Assert.False(winget.Ran("uninstall") || winget.Ran("install"));
    }

    [Fact]
    public async Task An_installer_that_is_not_the_manifests_removes_nothing()
    {
        var winget = new FakeWinget(TempRoot)
        {
            Show = _ => new ProcessRunResult(0, $"Version: 2.0\r\nInstaller:\r\n  Installer Type: wix\r\n  Installer SHA256: {new string('a', 64)}\r\n", ""),
        };

        var result = await InstallAsync(winget, ExecutionContextInfo.System);

        Assert.Contains("SHA-256", result.Message);
        Assert.False(winget.Ran("uninstall"));
    }

    [Fact]
    public async Task An_installer_already_downloaded_ahead_is_not_downloaded_again()
    {
        var winget = Winget();
        Directory.CreateDirectory(winget.Folder);
        var path = Path.Combine(winget.Folder, FakeWinget.Hash);
        await File.WriteAllBytesAsync(path, Installer);
        var update = Pending(ExecutionContextInfo.System);
        update.PrefetchedInstallerPath = path;

        var result = await InstallAsync(winget, ExecutionContextInfo.System, update);

        Assert.True(result.Success, result.Message);
        Assert.False(winget.Ran("download"));
        Assert.True(winget.InstallFoundTheDownload);
    }

    [Fact]
    public void Only_a_prefetch_of_this_id_version_and_hash_counts()
    {
        var hash = FakeWinget.Hash;
        var u = new PendingUpdate { AppId = "app", PrefetchedInstallerPath = Path.Combine(TempRoot, "defaultState", $"{Id}.2.0", hash) };
        Assert.True(WingetProvider.IsPrefetchOf(u, Id, "2.0", hash));
        Assert.True(WingetProvider.IsPrefetchOf(u, Id, "2.0", null));
        Assert.False(WingetProvider.IsPrefetchOf(u, Id, "2.1", hash));
        Assert.False(WingetProvider.IsPrefetchOf(u, "Vendor.Other", "2.0", hash));
        Assert.False(WingetProvider.IsPrefetchOf(u, Id, "2.0", new string('a', 64)));
        Assert.False(WingetProvider.IsPrefetchOf(new PendingUpdate { AppId = "app" }, Id, "2.0", hash));
    }

    /// <summary>A manifest that forbids the download, or a winget without the command, does not end the take-over: only the server is asked.</summary>
    [Theory]
    [InlineData(WingetProvider.ExitDownloadProhibited)]
    [InlineData(WingetProvider.ExitInvalidArguments)]
    public async Task What_cannot_be_downloaded_ahead_is_asked_for(int exit)
    {
        foreach (var (answer, replaced) in new[] { (WingetProvider.InstallerAnswer.Unknown, true), (WingetProvider.InstallerAnswer.Missing, false) })
        {
            var winget = new FakeWinget(TempRoot) { Download = new ProcessRunResult(exit, "", "") };
            var asked = new List<Uri>();

            var result = await InstallAsync(winget, ExecutionContextInfo.System, request: (u, _) => { asked.Add(u); return Task.FromResult(answer); });

            Assert.Equal(new Uri("https://example.test/app"), Assert.Single(asked));
            Assert.Equal(replaced, result.Success);
            Assert.Equal(replaced, winget.Ran("uninstall"));
        }
    }

    [Theory]
    [InlineData(WingetProvider.InstallerAnswer.Missing, false)]
    [InlineData(WingetProvider.InstallerAnswer.Unreachable, true)]
    public async Task An_msix_package_is_not_downloaded_but_its_server_must_have_it(object answer, bool network)
    {
        var winget = new FakeWinget(TempRoot) { InstallerType = "msix" };

        var result = await InstallAsync(winget, User, request: (_, _) => Task.FromResult((WingetProvider.InstallerAnswer)answer));

        Assert.False(result.Success);
        Assert.Contains("left in place", result.Message);
        Assert.Equal(network, result.NetworkUnavailable);
        Assert.False(winget.Ran("download") || winget.Ran("uninstall"));
    }

    [Fact]
    public void Only_a_missing_file_or_no_connection_stops_the_take_over()
    {
        static WingetProvider.InstallerAnswer Status(HttpStatusCode s) => WingetProvider.JudgeInstallerAnswer(s, null);
        Assert.Equal(WingetProvider.InstallerAnswer.Missing, Status(HttpStatusCode.NotFound));
        Assert.Equal(WingetProvider.InstallerAnswer.Missing, Status(HttpStatusCode.Gone));
        foreach (var s in new[] { HttpStatusCode.OK, HttpStatusCode.PartialContent, HttpStatusCode.Forbidden, HttpStatusCode.MethodNotAllowed, HttpStatusCode.ServiceUnavailable })
            Assert.Equal(WingetProvider.InstallerAnswer.Unknown, Status(s));

        static WingetProvider.InstallerAnswer Failed(Exception e) => WingetProvider.JudgeInstallerAnswer(null, e);
        Assert.Equal(WingetProvider.InstallerAnswer.Unreachable, Failed(new HttpRequestException(HttpRequestError.NameResolutionError)));
        Assert.Equal(WingetProvider.InstallerAnswer.Unreachable, Failed(new HttpRequestException("refused", new SocketException())));
        Assert.Equal(WingetProvider.InstallerAnswer.Unreachable, Failed(new TaskCanceledException("timeout", new TimeoutException())));
        Assert.Equal(WingetProvider.InstallerAnswer.Unknown, Failed(new HttpRequestException(HttpRequestError.SecureConnectionError)));
    }

    // ---------------------------------------------------------------- what is owed after a failure

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_install_that_fails_after_the_removal_is_owed_and_no_other_id_runs(bool system)
    {
        // "No applicable installer" would normally hand over to the next id and its fallback.
        var winget = new FakeWinget(TempRoot) { Install = _ => new ProcessRunResult(WingetOutputParser.ExitNoApplicableInstaller, "No applicable installer found", "") };

        var result = await InstallAsync(winget, Context(system));

        Assert.False(result.Success);
        Assert.Equal(new OwedReinstall { WingetId = Id }, result.ReinstallOwed);
        Assert.Contains("may now be missing", result.Message);
        Assert.Single(winget.Calls, c => c.StartsWith("uninstall ", StringComparison.Ordinal));
        Assert.All(winget.Installs, NeverUnscoped);
    }

    [Fact]
    public async Task An_uninstall_that_leaves_the_application_listed_takes_the_record_back()
    {
        var winget = new FakeWinget(TempRoot) { Uninstall = _ => new ProcessRunResult(5, "access denied", "") };
        var told = new List<OwedReinstall?>();

        var result = await InstallAsync(winget, ExecutionContextInfo.System, told: told);

        Assert.False(result.Success);
        Assert.Null(result.ReinstallOwed);
        Assert.Equal([new OwedReinstall { WingetId = Id }, null], told);
        Assert.False(winget.Ran("install"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_uninstall_that_was_cut_off_is_owed_unless_the_application_is_still_listed(bool gone)
    {
        var winget = Winget();
        winget = new FakeWinget(TempRoot) { Uninstall = _ => { if (gone) winget.Listed = null; return new ProcessRunResult(-1, "", "", TimedOut: true); } };

        var result = await InstallAsync(winget, ExecutionContextInfo.System);

        Assert.False(result.Success);
        Assert.Equal(gone, result.ReinstallOwed is not null);
        Assert.False(winget.Ran("install"));
    }

    // ---------------------------------------------------------------- installing it again

    private static PendingUpdate Owed(ExecutionContextInfo c, string? type = null)
    {
        var u = Pending(c);
        u.ReinstallOwed = new OwedReinstall { WingetId = Id, InstallerType = type, SinceUtc = T0, AsOfUtc = T0 };
        return u;
    }

    [Theory]
    [InlineData(true, "--scope machine")]
    [InlineData(false, "--scope user")]
    public async Task A_missing_application_is_installed_not_upgraded_and_nothing_is_removed(bool system, string scope)
    {
        var winget = new FakeWinget(TempRoot) { Listed = null };

        var result = await InstallAsync(winget, Context(system), Owed(Context(system)));

        Assert.True(result.Success, result.Message);
        Assert.Equal("2.0", result.InstalledVersion);
        Assert.False(result.PartialUpgrade);
        Assert.Contains(scope, Assert.Single(winget.Installs));
        Assert.DoesNotContain("--force", winget.Installs.Single());
        Assert.False(winget.Ran("upgrade") || winget.Ran("uninstall"));
    }

    [Fact]
    public async Task In_a_users_session_the_second_attempt_asks_for_the_msix_and_never_for_any_installer()
    {
        var winget = new FakeWinget(TempRoot) { Listed = null, InstallerType = "msix" };
        winget.Install = args => new ProcessRunResult(args.Contains("--installer-type msix") ? 0 : WingetOutputParser.ExitNoApplicableInstaller, "", "");

        var result = await InstallAsync(winget, User, Owed(User, "msix"));

        Assert.True(result.Success, result.Message);
        Assert.All(winget.Installs, NeverUnscoped);
        Assert.Contains(winget.Installs, c => c.Contains("--installer-type msix"));
    }

    [Fact]
    public async Task A_users_missing_application_without_a_per_user_installer_stays_missing_rather_than_unscoped()
    {
        var winget = new FakeWinget(TempRoot) { Listed = null, Install = _ => new ProcessRunResult(WingetOutputParser.ExitNoApplicableInstaller, "No applicable installer found", "") };

        var result = await InstallAsync(winget, User, Owed(User));

        Assert.False(result.Success);
        Assert.NotNull(result.ReinstallOwed);
        Assert.NotEmpty(winget.Installs);
        Assert.All(winget.Installs, NeverUnscoped);
    }

    private static void NeverUnscoped(string install) =>
        Assert.True(install.Contains(" --scope user") || install.Contains(" --scope machine") || install.Contains(" --installer-type msix"), install);

    [Theory]
    [InlineData(NoNetwork, true, false)]
    [InlineData(WingetOutputParser.ExitInstallInProgress, false, true)]
    [InlineData(1, false, false)]
    public async Task A_failed_attempt_stays_owed_and_keeps_the_reason_for_a_hold(int exit, bool network, bool busy)
    {
        var winget = new FakeWinget(TempRoot) { Listed = null, Install = _ => new ProcessRunResult(exit, "", "") };

        var result = await InstallAsync(winget, ExecutionContextInfo.System, Owed(ExecutionContextInfo.System));

        Assert.False(result.Success);
        Assert.NotNull(result.ReinstallOwed);
        Assert.Equal((network, busy), (result.NetworkUnavailable, result.InstallerBusy));
    }

    [Fact]
    public async Task An_older_version_is_better_than_none_and_the_update_stays_pending()
    {
        var winget = new FakeWinget(TempRoot) { Listed = null, InstalledVersion = "1.5" };

        var result = await InstallAsync(winget, ExecutionContextInfo.System, Owed(ExecutionContextInfo.System));

        Assert.True(result.Success, result.Message);
        Assert.True(result.PartialUpgrade);
        Assert.Equal("1.5", result.InstalledVersion);
    }

    [Fact]
    public async Task An_application_that_is_there_after_all_is_left_alone_until_its_own_turn()
    {
        var winget = Winget();
        var told = new List<OwedReinstall?>();

        var result = await InstallAsync(winget, ExecutionContextInfo.System, Owed(ExecutionContextInfo.System), told);

        // This turn did not ask for the running application to be closed.
        Assert.False(winget.Ran("upgrade") || winget.Ran("uninstall") || winget.Ran("install"));
        Assert.False(result.Success);
        Assert.Null(result.ReinstallOwed);
        Assert.Null(Assert.Single(told));

        var u = Pending(ExecutionContextInfo.System);
        u.State = UpdateState.Installing;
        OwedReinstalls.MarkFoundInstalled(u, result.InstalledVersion);
        Assert.Equal((UpdateState.Available, 0, "1.0"), (u.State, u.FailureCount, u.InstalledVersion));
    }

    // ---------------------------------------------------------------- the record on the service's side

    private static readonly TimeSpan Interval = TimeSpan.FromHours(4);

    private static (Dictionary<string, PendingUpdate> State, PendingUpdate Update) AfterFailure(int failures = 1)
    {
        var u = Pending(ExecutionContextInfo.System);
        var result = InstallResult.Fail("removed; installing failed") with { ReinstallOwed = new OwedReinstall { WingetId = Id } };
        for (var i = 0; i < failures; i++)
        {
            PolicyEngine.MarkInstalling(u, T0);
            OwedReinstalls.RecordFailure(u, result, T0);
            PolicyEngine.MarkFailed(u, result.Message!, T0);
        }
        return (new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase) { [u.Key] = u }, u);
    }

    private static MergeSummary Scan(Dictionary<string, PendingUpdate> state, DateTimeOffset at, string? installed, string? available = null)
    {
        var outcome = new ScanOutcome(new UpdateCheckResult
        {
            AppId = "app", IsInstalled = installed is not null, InstalledVersion = installed, AvailableVersion = available, UpdateAvailable = available is not null,
            Source = UpdateSource.Winget, WingetId = installed is null ? null : Id,
        }, App, InstallContext.System, null);
        return PolicyEngine.Merge(state, [outcome], new HashSet<string>(StringComparer.OrdinalIgnoreCase) { outcome.Key }, at);
    }

    [Fact]
    public void A_missing_application_survives_the_scans_and_is_installed_again_by_itself()
    {
        var (state, u) = AfterFailure();

        Scan(state, T0.AddMinutes(10), installed: null);
        Assert.Equal(UpdateState.Failed, u.State); // the retry interval of every failed update

        Scan(state, T0.AddHours(1), installed: null);
        Assert.Same(u, Assert.Single(state).Value);
        Assert.Equal(UpdateState.Available, u.State);
        Assert.Equal(("2.0", Id), (u.AvailableVersion, u.WingetId));
        // AutoInstall is off, and the processes of an application that is gone are in nobody's way.
        Assert.False(u.AutoInstall);
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, T0.AddHours(1), Interval, false).Kind);
        u.ProcessNames = ["app"];
        Assert.Empty(u.ProcessesToClose());
        Assert.False(PolicyEngine.MayPrefetch(u));
    }

    [Fact]
    public void After_the_last_automatic_retry_only_the_users_install_tries_again()
    {
        var (state, u) = AfterFailure(PolicyEngine.MaxAutomaticRetries);

        Scan(state, T0.AddDays(1), installed: null);
        Assert.Equal(UpdateState.Failed, u.State);
        Assert.NotNull(u.ReinstallOwed);

        PolicyEngine.RequestInstall(u, T0.AddDays(1));
        Assert.Equal(PolicyActionKind.Install, PolicyEngine.Decide(u, T0.AddDays(1), Interval, false).Kind);
    }

    [Fact]
    public void The_record_ends_after_a_week_from_the_removal_not_from_the_last_attempt()
    {
        var (state, u) = AfterFailure();
        OwedReinstalls.RecordFailure(u, InstallResult.Fail("again"), T0.AddDays(6));
        Assert.Equal((T0, T0.AddDays(6)), (u.ReinstallOwed!.SinceUtc!.Value, u.ReinstallOwed.AsOfUtc!.Value));

        Scan(state, T0.AddDays(6).AddHours(23), installed: null);
        Assert.Single(state);
        Scan(state, T0 + OwedReinstalls.Limit, installed: null);
        Assert.Empty(state);
    }

    [Fact]
    public void A_missing_application_nobody_can_check_is_forgotten_after_the_same_time()
    {
        var (state, _) = AfterFailure();

        PolicyEngine.Merge(state, [], new HashSet<string>(), T0.AddDays(1));
        Assert.Single(state);
        PolicyEngine.Merge(state, [], new HashSet<string>(), T0.AddDays(8));
        Assert.Empty(state);
    }

    [Fact]
    public void Finding_it_installed_ends_the_record_but_not_a_scan_from_before_the_removal()
    {
        var (state, u) = AfterFailure();

        Scan(state, T0.AddMinutes(-1), installed: "1.0", available: "2.0");
        Assert.NotNull(u.ReinstallOwed);

        Scan(state, T0.AddMinutes(5), installed: "1.0", available: "2.1");
        Assert.Null(u.ReinstallOwed);
        Assert.Null(u.LastError);
        Assert.Equal("2.1", u.AvailableVersion);
    }

    [Fact]
    public void Leaving_the_configuration_ends_the_record()
    {
        var (state, _) = AfterFailure();
        PolicyEngine.PruneUnconfigured(state, []);
        Assert.Empty(state);
    }

    [Fact]
    public void On_automatic_context_a_missing_application_is_not_ruled_out_for_being_found_elsewhere()
    {
        var (_, u) = AfterFailure();
        Assert.Empty(PolicyEngine.RuledOutKeys([u], App with { Context = InstallContext.Auto }, foundMachineWide: false, [User.UserSid!], [User.UserSid!]));
        Assert.Single(PolicyEngine.RuledOutKeys([u], App with { Context = InstallContext.User }, foundMachineWide: false, [User.UserSid!], [User.UserSid!]));
    }

    [Fact]
    public void A_success_at_any_version_clears_the_record_and_a_silent_failure_does_not()
    {
        var (_, u) = AfterFailure();
        Assert.True(OwedReinstalls.RecordFailure(u, InstallResult.Fail("Install timed out"), T0.AddHours(1)));
        Assert.NotNull(u.ReinstallOwed);
        PolicyEngine.MarkInstalled(u, InstallResult.Ok() with { InstalledVersion = "2.0" }, T0.AddHours(2));
        Assert.Null(u.ReinstallOwed);
        Assert.Equal(UpdateState.Installed, u.State);

        (_, u) = AfterFailure();
        PolicyEngine.MarkPartiallyInstalled(u, InstallResult.Ok() with { InstalledVersion = "1.5", PartialUpgrade = true }, T0.AddHours(2));
        Assert.Null(u.ReinstallOwed);

        Assert.False(OwedReinstalls.RecordFailure(Pending(User), InstallResult.Fail("never removed"), T0));
    }

    [Fact]
    public void What_a_tray_reports_is_checked()
    {
        var u = Pending(User);
        OwedReinstalls.Mark(u, new OwedReinstall { WingetId = "x\" --override \"calc", InstallerType = "exe --force", SinceUtc = T0.AddYears(5) }, T0);
        Assert.Equal(new OwedReinstall { WingetId = Id, SinceUtc = T0, AsOfUtc = T0 }, u.ReinstallOwed);
    }

    // ---------------------------------------------------------------- persistence, the pipe and the words

    [Fact]
    public void The_record_travels_and_older_peers_know_nothing_of_it()
    {
        var (_, u) = AfterFailure();
        var state = Assert.IsType<StateMessage>(IpcJson.Deserialize(IpcJson.Serialize(new StateMessage { Updates = [u] })));
        Assert.Equal(u.ReinstallOwed, state.Updates.Single().ReinstallOwed);
        Assert.Equal(u.ReinstallOwed, u.Clone().ReinstallOwed);

        var result = new UserInstallResultMessage { UpdateKey = "k", Result = InstallResult.Fail("x") with { ReinstallOwed = new OwedReinstall { WingetId = Id, InstallerType = "msix" } } };
        Assert.Equal(result.Result!.ReinstallOwed, Assert.IsType<UserInstallResultMessage>(IpcJson.Deserialize(IpcJson.Serialize(result))).Result!.ReinstallOwed);

        var progress = new UserInstallProgressMessage { UpdateKey = "k", RemovingInstall = true, ReinstallOwed = new OwedReinstall { WingetId = Id } };
        var back = Assert.IsType<UserInstallProgressMessage>(IpcJson.Deserialize(IpcJson.Serialize(progress)));
        Assert.True(back.RemovingInstall);
        Assert.Equal(progress.ReinstallOwed, back.ReinstallOwed);

        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<PendingUpdate>("{\"appId\":\"app\"}", IpcJson.Options)!.ReinstallOwed);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<InstallResult>("{\"success\":false}", IpcJson.Options)!.ReinstallOwed);
    }

    [Fact]
    public void Everyone_is_told_that_the_application_is_missing()
    {
        var (_, u) = AfterFailure();

        Assert.Contains("not installed", OwedReinstallText.Status(u, T0));
        Assert.Contains("automatically", OwedReinstallText.Status(u, T0));
        var (title, body) = UpdateCoordinator.ComposeNotification(u, NotificationKind.Failed);
        Assert.Contains("not installed", title);
        Assert.Contains("installed again", body);
        Assert.Contains("not installed", OwedReinstalls.ReportedError(u));

        u.FailureCount = PendingUpdate.MaxAutomaticRetries;
        Assert.DoesNotContain("automatically", OwedReinstallText.Status(u, T0));
        u.State = UpdateState.Available;
        Assert.Contains("shortly", OwedReinstallText.Status(u, T0));
        u.State = UpdateState.Installing;
        Assert.Null(OwedReinstallText.Status(u, T0));

        u.ReinstallOwed = null;
        Assert.Null(OwedReinstallText.Status(u, T0));
        Assert.False(OwedReinstallText.IsMissing(u));
    }

    /// <summary>With nothing seen running, a late "Close apps and update" must not fall back to the names of an application that is not there.</summary>
    [Fact]
    public void An_owed_reinstall_never_names_the_removed_applications_processes()
    {
        const string inUse = @"C:\Program Files\Git\usr\bin\bash.exe";
        var u = new PendingUpdate { AppId = "app", ProcessNames = ["app", inUse], InUseProcessPaths = [inUse] };
        Assert.Equal(["app", "bash"], BlockingProcessSummary.NamesFor(u));

        u.ReinstallOwed = new OwedReinstall { WingetId = "App.App" };
        Assert.Equal(["bash"], BlockingProcessSummary.NamesFor(u));
        u.InUseProcessPaths = [];
        Assert.Empty(BlockingProcessSummary.NamesFor(u));
    }
}
