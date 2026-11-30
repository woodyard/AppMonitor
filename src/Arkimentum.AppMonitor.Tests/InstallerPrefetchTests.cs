using System.Security.Cryptography;
using System.Text;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;
using Arkimentum.AppMonitor.Service;
using Arkimentum.AppMonitor.Service.Policy;
using Arkimentum.AppMonitor.Tray.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// "When an app needs to be closed in order to be updated, close it as close to the update as possible - after the
/// download." The install turn downloads the installer first (winget download, moved into winget's own download folder
/// under its SHA-256, where the install finds it and does not download again) and asks the user to close the application
/// only once it is on disk.
/// </summary>
public sealed class InstallerPrefetchTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AppMonitorPrefetchTests", Guid.NewGuid().ToString("N"));

    public InstallerPrefetchTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ---------------------------------------------------------------- winget's download folder

    [Theory]
    [InlineData("Git.Git", "2.56.1", "Git.Git.2.56.1")]
    [InlineData("Google.Chrome.EXE", "145.0.7632.160", "Google.Chrome.EXE.145.0.7632.160")]
    [InlineData("A.B", "1:2", "A.B.1_2")]
    [InlineData("A.B", "1/2|3", "A.B.1_2_3")]
    [InlineData("A.B", "1.0.", "A.B.1.0_")]
    [InlineData("A.B", "1. ", "A.B.1_")]
    public void Winget_names_its_download_folder_id_dot_version_made_path_safe(string id, string version, string expected) =>
        Assert.Equal(expected, WingetPrefetch.TempFolderName(id, version));

    [Fact]
    public void A_folder_name_of_more_than_255_characters_is_its_sha256()
    {
        var name = WingetPrefetch.TempFolderName(new string('a', 250), "1.2.3.4.5");
        Assert.Equal(64, name.Length);
        Assert.True(WingetPrefetch.IsHashName(name));
    }

    [Fact]
    public void The_folder_the_download_just_used_is_found_under_defaultState_and_a_leftover_is_not()
    {
        var systemRoot = Path.Combine(_root, "SystemTemp", "WinGet");
        var userRoot = Path.Combine(_root, "Temp", "WinGet");
        var used = Directory.CreateDirectory(Path.Combine(systemRoot, "defaultState", "Git.Git.2.56.1"));
        var leftover = Directory.CreateDirectory(Path.Combine(userRoot, "Git.Git.2.56.1"));
        leftover.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-3);

        var found = WingetPrefetch.ResolveTempFolder([userRoot, systemRoot], "Git.Git.2.56.1", DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal(used.FullName, found);

        Assert.Null(WingetPrefetch.ResolveTempFolder([userRoot], "Git.Git.2.56.1", DateTime.UtcNow.AddMinutes(-1)));
        Assert.Null(WingetPrefetch.ResolveTempFolder([Path.Combine(_root, "missing")], "Git.Git.2.56.1", DateTime.MinValue));
    }

    [Fact]
    public void Only_a_hash_named_installer_is_ever_deleted_and_its_empty_folder_with_it()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "WinGet", "Git.Git.2.56.1")).FullName;
        var hash = Path.Combine(folder, new string('a', 64));
        var other = Path.Combine(_root, "WinGet", "Git-2.56.1-64-bit.exe");
        File.WriteAllText(hash, "x");
        File.WriteAllText(other, "y");

        Assert.False(WingetPrefetch.DeleteInstaller(other));
        Assert.True(File.Exists(other));
        Assert.True(WingetPrefetch.DeleteInstaller(hash));
        Assert.False(File.Exists(hash));
        Assert.False(Directory.Exists(folder));
        Assert.False(WingetPrefetch.DeleteInstaller(hash));
        Assert.False(WingetPrefetch.DeleteInstaller(null));
    }

    [Fact]
    public void Only_a_hash_named_file_in_a_package_folder_under_ones_own_winget_folder_may_be_deleted()
    {
        var root = Path.Combine(_root, "Temp", "WinGet");
        var hash = new string('c', 64);
        Assert.True(WingetPrefetch.IsOwnInstallerPath(Path.Combine(root, "Git.Git.2.56.1", hash), [root]));
        Assert.True(WingetPrefetch.IsOwnInstallerPath(Path.Combine(root, "defaultState", "Git.Git.2.56.1", hash), [root]));
        Assert.False(WingetPrefetch.IsOwnInstallerPath(Path.Combine(root, "Git.Git.2.56.1", "Git-2.56.1-64-bit.exe"), [root]));
        Assert.False(WingetPrefetch.IsOwnInstallerPath(Path.Combine(root, hash), [root]));
        Assert.False(WingetPrefetch.IsOwnInstallerPath(Path.Combine(_root, "Documents", "Git.Git.2.56.1", hash), [root]));
        Assert.False(WingetPrefetch.IsOwnInstallerPath(Path.Combine(root, "a", "b", "c", hash), [root]));
        Assert.False(WingetPrefetch.IsOwnInstallerPath(Path.Combine(root, "..", "..", "Git.Git.2.56.1", hash), [root]));
        Assert.False(WingetPrefetch.IsOwnInstallerPath(null, [root]));
    }

    [Fact]
    public void A_download_a_service_stop_interrupted_is_not_shown_as_running_after_the_restart()
    {
        var u = GitUpdate();
        u.PrefetchingSinceUtc = T0;
        PolicyEngine.ClearInstallProgress(u); // what loading the state does for every update
        Assert.Null(u.PrefetchingSinceUtc);
        Assert.False(InstallProgressText.IsPrefetching(u));
    }

    // ---------------------------------------------------------------- the selection

    [Theory]
    [InlineData("--custom \"A B\" --installer-type msi -a arm64 --locale=en-US --force", "--installer-type msi -a arm64 --locale=en-US")]
    [InlineData("--architecture x64 --override \"/S /D=C:\\x\"", "--architecture x64")]
    [InlineData("--custom MSIRESTARTMANAGERCONTROL=Disable", null)]
    [InlineData("--custom USE_MU=0", null)]
    [InlineData("--locale en-GB", "--locale en-GB")]
    [InlineData("--installer-type", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_the_arguments_that_select_the_installer_go_to_the_download(string? extra, string? expected) =>
        Assert.Equal(expected, WingetPrefetch.SelectionArguments(extra));

    [Fact]
    public void The_download_command_names_id_version_source_scope_and_selection_and_skips_dependencies()
    {
        var args = WingetPrefetch.DownloadArguments("Git.Git", "2.56.1", "winget", " --scope machine", "--architecture x64",
            @"C:\Windows\SystemTemp\Arkimentum.AppMonitor.Prefetch\abc", "--verbose-logs");
        Assert.Equal(@"download --id Git.Git --exact --version 2.56.1 --source winget --scope machine --architecture x64 --skip-dependencies " +
                     @"--download-directory C:\Windows\SystemTemp\Arkimentum.AppMonitor.Prefetch\abc --accept-package-agreements --accept-source-agreements --disable-interactivity --verbose-logs",
            args);
        Assert.Contains("--download-directory \"C:\\Temp Dir\\x\"", WingetPrefetch.DownloadArguments("A", "1", null, " --scope user", null, @"C:\Temp Dir\x", null));
    }

    [Theory]
    [InlineData("2.56.1", true)]
    [InlineData("145.0.7632.160", true)]
    [InlineData("1.2.3…", false)]
    [InlineData("Unknown", false)]
    [InlineData("< 1.0", false)]
    [InlineData(null, false)]
    public void Only_a_whole_known_version_can_name_a_download(string? version, bool expected) =>
        Assert.Equal(expected, WingetPrefetch.IsNameableVersion(version));

    [Theory]
    [InlineData("msix", true)]
    [InlineData("appx", true)]
    [InlineData("msstore", true)]
    [InlineData("exe", false)]
    [InlineData("inno", false)]
    [InlineData("wix", false)]
    [InlineData(null, false)]
    public void Msix_and_store_installers_are_not_downloaded_ahead(string? type, bool expected) =>
        Assert.Equal(expected, WingetPrefetch.IsStreamedInstaller(type));

    [Fact]
    public void Winget_output_gives_the_hash_and_the_downloaded_file()
    {
        const string show = "Found Git [Git.Git]\r\nVersion: 2.56.1\r\nInstaller:\r\n  Installer Type: inno\r\n  Installer Url: https://github.com/x/Git-2.56.1-64-bit.exe\r\n" +
                            "  Installer SHA256: 9F0E6C2BC0C6A6C9C4B5C10C5B5A0A3C4B2D7F1E0A9B8C7D6E5F4A3B2C1D0E9F\r\n";
        Assert.Equal("9f0e6c2bc0c6a6c9c4b5c10c5b5a0a3c4b2d7f1e0a9b8c7d6e5f4a3b2c1d0e9f", WingetPrefetch.ParseInstallerSha256(show));
        Assert.Null(WingetPrefetch.ParseInstallerSha256("Installer SHA256: nope"));

        // Seen on this machine (winget 1.30.310, jqlang.jq 1.8.2).
        const string download = "Found jq [jqlang.jq] Version 1.8.2\r\nDependencies skipped.\r\nDownloading https://github.com/jqlang/jq/releases/download/jq-1.8.2/jq-windows-amd64.exe\r\n" +
                                "Successfully verified installer hash\r\nInstaller downloaded: C:\\Temp\\dl1\\jq_1.8.2_X64_portable_en-US.exe\r\n";
        Assert.Equal(@"C:\Temp\dl1\jq_1.8.2_X64_portable_en-US.exe", WingetPrefetch.ParseDownloadedPath(download));
        Assert.Null(WingetPrefetch.ParseDownloadedPath("Successfully verified installer hash"));
    }

    // ---------------------------------------------------------------- the provider, with a scripted winget

    private static readonly AppPolicy Git = new() { AppId = "git", DisplayName = "Git", Source = UpdateSource.Winget, WingetId = "Git.Git" };

    private static PendingUpdate GitUpdate(string? extra = null) => new()
    {
        AppId = "git",
        DisplayName = "Git",
        Source = UpdateSource.Winget,
        Context = InstallContext.System,
        InstalledVersion = "2.55.0",
        AvailableVersion = "2.56.1",
        WingetId = "Git.Git",
        WingetSourceName = "winget",
        WingetExtraArgs = extra,
    };

    /// <summary>winget as the download sees it: "show" names the installer, "download" writes it into -d and touches winget's own folder.</summary>
    private sealed class FakeWinget(string tempRoot, byte[] installer)
    {
        public List<string> Calls { get; } = [];
        public string InstallerType { get; init; } = "inno";
        public string? ShowHash { get; init; }
        public ProcessRunResult? DownloadAnswer { get; init; }
        public bool CreateWingetFolder { get; init; } = true;

        public Task<ProcessRunResult> Run(string args, TimeSpan timeout, ExecutionContextInfo context, CancellationToken ct)
        {
            lock (Calls) Calls.Add(args);
            if (args.StartsWith("show ", StringComparison.Ordinal))
            {
                var hash = ShowHash ?? Convert.ToHexString(SHA256.HashData(installer));
                return Task.FromResult(new ProcessRunResult(0,
                    $"Found Git [Git.Git]\r\nVersion: 2.56.1\r\nInstaller:\r\n  Installer Type: {InstallerType}\r\n  Installer SHA256: {hash}\r\n", string.Empty));
            }
            if (args.StartsWith("download ", StringComparison.Ordinal))
            {
                if (DownloadAnswer is not null) return Task.FromResult(DownloadAnswer);
                var dir = DirectoryArgument(args);
                if (CreateWingetFolder) Directory.CreateDirectory(Path.Combine(tempRoot, "defaultState", "Git.Git.2.56.1"));
                var file = Path.Combine(dir, "Git_2.56.1_machine_X64_inno_en-US.exe");
                File.WriteAllBytes(file, installer);
                File.WriteAllText(Path.Combine(dir, "Git_2.56.1_machine_X64_inno_en-US.yaml"), "PackageIdentifier: Git.Git");
                return Task.FromResult(new ProcessRunResult(0,
                    $"Found Git [Git.Git] Version 2.56.1\r\nDownloading https://github.com/x/Git-2.56.1-64-bit.exe\r\nSuccessfully verified installer hash\r\nInstaller downloaded: {file}\r\n",
                    string.Empty));
            }
            throw new InvalidOperationException($"unexpected winget call: {args}");
        }

        private static string DirectoryArgument(string args)
        {
            const string marker = "--download-directory ";
            var rest = args[(args.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];
            return rest.StartsWith('"') ? rest[1..rest.IndexOf('"', 1)] : rest[..rest.IndexOf(' ')];
        }
    }

    private WingetProvider Provider(FakeWinget winget, string tempRoot) =>
        new(NullLogger<WingetProvider>.Instance, new ProviderOptions())
        {
            LookupRunner = winget.Run,
            InstallRunner = winget.Run,
            WingetTempRoots = [tempRoot],
            PrefetchStagingRoot = Path.Combine(_root, "staging"),
        };

    private static readonly byte[] Installer = Encoding.UTF8.GetBytes("MZ pretend this is Git's 70 MB installer");

    [Fact]
    public async Task The_installer_lands_in_wingets_folder_under_its_sha256_where_the_upgrade_finds_it()
    {
        var tempRoot = Path.Combine(_root, "SystemTemp", "WinGet");
        var winget = new FakeWinget(tempRoot, Installer);
        var result = await Provider(winget, tempRoot).PrefetchInstallerAsync(Git, GitUpdate("--custom USE_MU=0 --architecture x64"), ExecutionContextInfo.System, null, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        var expected = Path.Combine(tempRoot, "defaultState", "Git.Git.2.56.1", Convert.ToHexStringLower(SHA256.HashData(Installer)));
        Assert.Equal(expected, result.FilePath);
        Assert.Equal(Installer, File.ReadAllBytes(expected));
        Assert.Equal("Git.Git", result.WingetId);
        Assert.Equal("2.56.1", result.Version);
        Assert.Equal("inno", result.InstallerType);
        Assert.Equal(Installer.Length, result.Bytes);
        // The agent's own folder is gone, manifest and all.
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "staging", WingetPrefetch.StagingFolderName)));

        var download = Assert.Single(winget.Calls, c => c.StartsWith("download ", StringComparison.Ordinal));
        Assert.Contains("--id Git.Git --exact --version 2.56.1 --source winget --scope machine --architecture x64 --skip-dependencies", download);
        Assert.DoesNotContain("--custom", download);
        var show = Assert.Single(winget.Calls, c => c.StartsWith("show ", StringComparison.Ordinal));
        Assert.Contains("--version 2.56.1", show);
        Assert.Contains("--scope machine --architecture x64", show);
    }

    [Fact]
    public async Task In_a_users_session_the_users_scope_is_selected()
    {
        var tempRoot = Path.Combine(_root, "Temp", "WinGet");
        var winget = new FakeWinget(tempRoot, Installer);
        var user = new ExecutionContextInfo { IsSystem = false, UserSid = "S-1-5-21-1", SessionId = 1 };
        var update = GitUpdate();
        update.Context = InstallContext.User;
        var result = await Provider(winget, tempRoot).PrefetchInstallerAsync(Git, update, user, null, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Contains(" --scope user", Assert.Single(winget.Calls, c => c.StartsWith("download ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("msix")]
    [InlineData("appx")]
    public async Task An_msix_installer_is_not_downloaded_ahead(string type)
    {
        var tempRoot = Path.Combine(_root, "SystemTemp", "WinGet");
        var winget = new FakeWinget(tempRoot, Installer) { InstallerType = type };
        var result = await Provider(winget, tempRoot).PrefetchInstallerAsync(Git, GitUpdate(), ExecutionContextInfo.System, null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.NotApplicable);
        Assert.DoesNotContain(winget.Calls, c => c.StartsWith("download ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_download_the_network_refused_is_reported_as_such()
    {
        var tempRoot = Path.Combine(_root, "SystemTemp", "WinGet");
        var winget = new FakeWinget(tempRoot, Installer)
        {
            DownloadAnswer = new ProcessRunResult(unchecked((int)0x80072EE7), "Downloading https://github.com/x/Git-2.56.1-64-bit.exe\r\nInternetOpenUrl() failed. 0x80072ee7\r\n", string.Empty),
        };
        var result = await Provider(winget, tempRoot).PrefetchInstallerAsync(Git, GitUpdate(), ExecutionContextInfo.System, null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.NetworkUnavailable);
        Assert.False(result.NotApplicable);
    }

    [Fact]
    public async Task Without_wingets_folder_nothing_is_left_behind_and_the_install_downloads_itself()
    {
        var tempRoot = Path.Combine(_root, "SystemTemp", "WinGet");
        var winget = new FakeWinget(tempRoot, Installer) { CreateWingetFolder = false };
        var result = await Provider(winget, tempRoot).PrefetchInstallerAsync(Git, GitUpdate(), ExecutionContextInfo.System, null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(result.NetworkUnavailable);
        Assert.Contains("Git.Git.2.56.1", result.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "staging", WingetPrefetch.StagingFolderName)));
    }

    [Fact]
    public async Task A_file_whose_hash_is_not_the_manifests_is_not_put_in_wingets_folder()
    {
        var tempRoot = Path.Combine(_root, "SystemTemp", "WinGet");
        var winget = new FakeWinget(tempRoot, Installer) { ShowHash = new string('0', 64) };
        var result = await Provider(winget, tempRoot).PrefetchInstallerAsync(Git, GitUpdate(), ExecutionContextInfo.System, null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(tempRoot, "defaultState", "Git.Git.2.56.1")));
    }

    [Fact]
    public async Task A_web_update_or_a_cut_version_is_not_downloaded_ahead()
    {
        var tempRoot = Path.Combine(_root, "SystemTemp", "WinGet");
        var winget = new FakeWinget(tempRoot, Installer);
        var web = GitUpdate();
        web.Source = UpdateSource.Web;
        Assert.True((await Provider(winget, tempRoot).PrefetchInstallerAsync(Git, web, ExecutionContextInfo.System, null, CancellationToken.None)).NotApplicable);
        var cut = GitUpdate();
        cut.AvailableVersion = "2.56…";
        Assert.True((await Provider(winget, tempRoot).PrefetchInstallerAsync(Git, cut, ExecutionContextInfo.System, null, CancellationToken.None)).NotApplicable);
        Assert.Empty(winget.Calls);
    }

    // ---------------------------------------------------------------- the rules of the turn

    private static PendingUpdate Prefetched(string version = "2.56.1", DateTimeOffset? at = null)
    {
        var u = GitUpdate();
        PolicyEngine.MarkPrefetched(u, version, @"C:\Windows\SystemTemp\WinGet\defaultState\Git.Git.2.56.1\" + new string('a', 64), at ?? T0);
        return u;
    }

    [Fact]
    public void A_download_is_usable_for_the_version_it_was_made_for_and_not_for_ever()
    {
        Assert.True(PolicyEngine.HasUsablePrefetch(Prefetched(), T0.AddHours(1)));
        Assert.False(PolicyEngine.HasUsablePrefetch(Prefetched("2.56.0"), T0.AddHours(1)));
        Assert.False(PolicyEngine.HasUsablePrefetch(Prefetched(), T0 + PolicyEngine.PrefetchMaxAge));
        Assert.False(PolicyEngine.HasUsablePrefetch(GitUpdate(), T0));
        var cleared = Prefetched();
        PolicyEngine.ClearPrefetch(cleared);
        Assert.False(PolicyEngine.HasUsablePrefetch(cleared, T0));
        Assert.Null(cleared.PrefetchedVersion);
        Assert.Null(cleared.PrefetchedAtUtc);
    }

    [Fact]
    public void Only_winget_updates_of_a_nameable_version_not_given_up_on_are_downloaded_ahead()
    {
        Assert.True(PolicyEngine.MayPrefetch(GitUpdate()));
        var web = GitUpdate();
        web.Source = UpdateSource.Web;
        Assert.False(PolicyEngine.MayPrefetch(web));
        var skipped = GitUpdate();
        PolicyEngine.MarkPrefetchSkipped(skipped, "2.56.1");
        Assert.False(PolicyEngine.MayPrefetch(skipped));
        // A newer version tries again.
        skipped.AvailableVersion = "2.57.0";
        Assert.True(PolicyEngine.MayPrefetch(skipped));
    }

    [Theory]
    [InlineData(TurnAction.PromptClose, true, false, true)]
    [InlineData(TurnAction.CloseAndInstall, true, false, true)]
    [InlineData(TurnAction.Yield, true, false, false)]     // the installs ahead go first; the download comes when it would ask
    [InlineData(TurnAction.Install, false, false, false)]  // nothing to close: one winget run, as before
    [InlineData(TurnAction.PromptClose, false, false, false)]
    [InlineData(TurnAction.PromptClose, true, true, false)] // on disk already: ask now
    public void The_turn_downloads_first_only_when_it_would_ask_or_close(TurnAction action, bool running, bool ready, bool expected) =>
        Assert.Equal(expected, PolicyEngine.ShouldPrefetchAtTurn(GitUpdate(), action, running, ready));

    [Fact]
    public void The_policy_ticks_close_prompt_waits_for_the_download_at_the_turn()
    {
        var prompt = new PolicyAction(PolicyActionKind.PromptClose, NotificationKind.CloseApplications);
        Assert.True(PolicyEngine.RoutesPromptToTurn(prompt, GitUpdate(), prefetchReady: false));
        Assert.False(PolicyEngine.RoutesPromptToTurn(prompt, GitUpdate(), prefetchReady: true));
        Assert.False(PolicyEngine.RoutesPromptToTurn(new PolicyAction(PolicyActionKind.Notify), GitUpdate(), prefetchReady: false));
        var skipped = GitUpdate();
        PolicyEngine.MarkPrefetchSkipped(skipped, "2.56.1");
        Assert.False(PolicyEngine.RoutesPromptToTurn(prompt, skipped, prefetchReady: false));
    }

    [Fact]
    public void A_prompt_sent_to_the_turn_installs_only_an_update_that_installs_by_itself()
    {
        // A mandatory update before its deadline only invites the user to close and update; closed meanwhile, it waits.
        var invited = GitUpdate();
        invited.Mandatory = true;
        invited.DeadlineUtc = T0.AddDays(3);
        invited.State = UpdateState.Available;
        Assert.False(PolicyEngine.InstallsWhenUnblocked(invited, T0));
        Assert.True(PolicyEngine.InstallsWhenUnblocked(invited, T0.AddDays(4)));

        var automatic = GitUpdate();
        automatic.AutoInstall = true;
        Assert.True(PolicyEngine.InstallsWhenUnblocked(automatic, T0));
        automatic.DeferredUntilUtc = T0.AddHours(1);
        Assert.False(PolicyEngine.InstallsWhenUnblocked(automatic, T0));

        var asked = GitUpdate();
        PolicyEngine.RequestInstall(asked, T0);
        Assert.True(PolicyEngine.InstallsWhenUnblocked(asked, T0));
    }

    [Fact]
    public void A_scan_that_supersedes_installs_or_drops_an_update_leaves_its_download_stale()
    {
        const string path = @"C:\x\" + "aaaa";
        PendingUpdate With(string key, Action<PendingUpdate>? change = null)
        {
            var u = GitUpdate();
            u.AppId = key;
            PolicyEngine.MarkPrefetched(u, "2.56.1", path + key, T0);
            change?.Invoke(u);
            return u;
        }
        var state = new Dictionary<string, PendingUpdate>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in new[]
                 {
                     With("kept"),
                     With("newer", u => u.AvailableVersion = "2.57.0"),
                     With("installed", u => u.State = UpdateState.Installed),
                     With("moved", u => u.PrefetchedInstallerPath = path + "elsewhere"),
                 })
            state[u.Key] = u;
        var before = new[] { "kept", "newer", "installed", "moved", "dropped" }
            .Select(k => (PendingUpdate.MakeKey(k, InstallContext.System, null), path + k)).ToList();

        var stale = PolicyEngine.StalePrefetches(before, state, T0.AddHours(1)).Select(s => s.Key).ToList();
        Assert.Equal(
            new[] { "newer", "installed", "moved", "dropped" }.Select(k => PendingUpdate.MakeKey(k, InstallContext.System, null)),
            stale);
    }

    // ---------------------------------------------------------------- what the tray sees

    [Fact]
    public void The_downloads_progress_is_laid_over_the_update_while_it_downloads_ahead()
    {
        var feed = new InstallProgressFeed();
        var u = GitUpdate();
        u.State = UpdateState.Available;
        feed.Begin(u.Key);
        feed.Offer(u.Key, new InstallProgress(InstallPhase.Downloading, 10, 100), T0);

        var idle = u.Clone();
        feed.Apply(idle);
        Assert.Null(idle.InstallPhase);

        u.PrefetchingSinceUtc = T0;
        var copy = u.Clone();
        feed.Apply(copy);
        Assert.Equal(InstallPhase.Downloading, copy.InstallPhase);
        Assert.Equal(10, copy.DownloadedBytes);
        Assert.Equal(100, copy.DownloadTotalBytes);
    }

    [Fact]
    public void The_card_says_it_downloads_and_that_the_user_is_asked_to_close_the_app_when_it_is_ready()
    {
        var u = GitUpdate();
        u.State = UpdateState.Available;
        u.PrefetchingSinceUtc = T0;
        Assert.True(InstallProgressText.IsPrefetching(u));
        Assert.Equal("Downloading · you'll be asked to close Git when it's ready", InstallProgressText.Format(u, T0).Status);

        u.InstallPhase = InstallPhase.Downloading;
        u.DownloadedBytes = 312L * 1024 * 1024;
        u.DownloadTotalBytes = 825L * 1024 * 1024;
        var view = InstallProgressText.Format(u, T0);
        Assert.Equal("Downloading · 312 of 825 MB · you'll be asked to close Git when it's ready", view.Status);
        Assert.False(view.IsIndeterminate);

        // Installing (after the close) is the install's own line again.
        u.State = UpdateState.Installing;
        u.InstallPhase = InstallPhase.Installing;
        Assert.False(InstallProgressText.IsPrefetching(u));
        Assert.DoesNotContain("asked to close", InstallProgressText.Format(u, T0).Status);
    }

    [Fact]
    public void The_download_messages_and_fields_cross_the_pipe()
    {
        var u = GitUpdate();
        u.PrefetchingSinceUtc = T0;
        PolicyEngine.MarkPrefetched(u, "2.56.1", @"C:\x\" + new string('b', 64), T0);
        u.PrefetchSkippedVersion = "2.55.9";
        var request = (RunUserPrefetchMessage)IpcJson.Deserialize(IpcJson.Serialize(new RunUserPrefetchMessage { Update = u, TimeoutMinutes = 45 }))!;
        Assert.Equal(45, request.TimeoutMinutes);
        Assert.Equal(u.PrefetchedInstallerPath, request.Update.PrefetchedInstallerPath);
        Assert.Equal("2.56.1", request.Update.PrefetchedVersion);
        Assert.Equal(T0, request.Update.PrefetchedAtUtc);
        Assert.Equal("2.55.9", request.Update.PrefetchSkippedVersion);

        var answer = (UserPrefetchResultMessage)IpcJson.Deserialize(IpcJson.Serialize(new UserPrefetchResultMessage
        {
            InReplyTo = request.MessageId,
            UpdateKey = u.Key,
            Result = InstallerPrefetchResult.Fail("offline", unchecked((int)0x80072EE7), network: true),
        }))!;
        Assert.Equal(request.MessageId, answer.InReplyTo);
        Assert.True(answer.Result.NetworkUnavailable);
        Assert.Equal(unchecked((int)0x80072EE7), answer.Result.ExitCode);
    }
}
