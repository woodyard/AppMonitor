using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// 0x8A15010A, "Installation failed. Restart your PC then try again", is a failure: nothing was installed. Its neighbours
/// 0x8A150109 and 0x8A15010B are installs that a restart completes. And: before the take-over uninstalls anything, winget
/// must have named the installer it would install, in whatever language it speaks.
/// </summary>
public class WingetRestartFirstTests
{
    /// <summary>Where a take-over that downloads its installer first works here, instead of the machine's own winget folders.</summary>
    private static readonly string TestWingetFolders = Path.Combine(Path.GetTempPath(), "AppMonitorTests", "winget");

    private const int RestartFirst = WingetOutputParser.ExitRebootRequiredForInstall;
    private const int Mismatch = WingetOutputParser.ExitUpdateInstallTechnologyMismatch;
    private const string Id = "Vendor.App";
    private static readonly ExecutionContextInfo User = new() { IsSystem = false, SessionId = 1, UserSid = "S-1-5-21-1-2-3-1001" };

    [Fact]
    public void Only_the_code_that_says_failed_is_a_failure()
    {
        Assert.Equal(unchecked((int)0x8A15010A), RestartFirst);
        var first = WingetProvider.InterpretWingetExitCode(RestartFirst);
        Assert.False(first.Success);
        Assert.False(first.RebootRequired);
        Assert.Contains("Restart the PC, then try again", first.Message);

        foreach (var code in new[] { WingetOutputParser.ExitRebootRequiredToFinish, WingetOutputParser.ExitRebootInitiated })
        {
            var done = WingetProvider.InterpretWingetExitCode(code);
            Assert.True(done.Success && done.RebootRequired);
        }
    }

    [Fact]
    public void The_install_for_all_users_keeps_the_reason()
    {
        var result = WingetProvider.InterpretAllUsersInstallExit(RestartFirst, new ProcessRunResult(RestartFirst, "Installation failed. Restart your PC then try again.", ""));

        Assert.False(result.Success);
        Assert.Contains("Restart the PC, then try again", result.Message);
    }

    /// <summary>winget for one application: every "show" answers the same, the upgrade and the install as scripted.</summary>
    private sealed class FakeWinget
    {
        public int UpgradeExit { get; init; } = Mismatch;
        public int InstallExit { get; init; }
        public string Show { get; init; } = Shown("Installer:", "Installer Type: wix", "Installer Url: https://example.test/app.msi");
        public string? MsixShow { get; init; }
        public List<string> Calls { get; } = [];
        private bool _removed;
        private bool _installed;

        public Task<ProcessRunResult> Run(string args, TimeSpan timeout, ExecutionContextInfo context, CancellationToken ct)
        {
            lock (Calls) Calls.Add(args);
            return Task.FromResult(args.Split(' ')[0] switch
            {
                "upgrade" => new ProcessRunResult(UpgradeExit, "", ""),
                "uninstall" => Removed(),
                "install" => Installed(),
                "show" => new ProcessRunResult(0, args.Contains("--installer-type msix") && MsixShow is not null ? MsixShow : Show, ""),
                "list" when args.Contains("--details") || (_removed && !_installed) => new ProcessRunResult(WingetOutputParser.ExitNoInstalledPackageFound, "", ""),
                _ => new ProcessRunResult(0, "Name Id         Version Source\r\n------------------------------\r\n" + $"App  Vendor.App {(_installed ? "2.0" : "1.0")}     winget\r\n", ""),
            });
        }

        private ProcessRunResult Removed() { _removed = true; return new(0, "", ""); }
        private ProcessRunResult Installed() { _installed = InstallExit == 0; return new(InstallExit, "", ""); }
        public bool Ran(string verb) => Calls.Any(c => c.StartsWith(verb + " ", StringComparison.Ordinal));
    }

    private static string Shown(string heading, params string[] lines) =>
        $"Found App [{Id}]\r\nVersion: 2.0\r\n{heading}\r\n" + string.Concat(lines.Select(l => $"  {l}\r\n"));

    private static Task<InstallResult> InstallAsync(FakeWinget winget, ExecutionContextInfo? context = null, bool replace = true)
    {
        var c = context ?? ExecutionContextInfo.System;
        var app = new AppPolicy { AppId = "app", DisplayName = "App", WingetId = Id, WingetReplaceOnMismatch = replace };
        var update = new PendingUpdate
        {
            AppId = "app", DisplayName = "App", InstalledVersion = "1.0", AvailableVersion = "2.0", Source = UpdateSource.Winget, Context = c.Context, WingetId = Id,
            WingetReplaceOnMismatch = replace,
        };
        return new WingetProvider(NullLogger<WingetProvider>.Instance, new ProviderOptions()) { LookupRunner = winget.Run, InstallRunner = winget.Run, WingetTempRoots = [TestWingetFolders], PrefetchStagingRoot = TestWingetFolders }
            .InstallAsync(app, update, c, null, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_upgrade_that_needs_a_restart_first_fails_and_starts_no_fallback(bool system)
    {
        var winget = new FakeWinget { UpgradeExit = RestartFirst };

        var result = await InstallAsync(winget, system ? ExecutionContextInfo.System : User);

        Assert.False(result.Success);
        Assert.Equal(RestartFirst, result.ExitCode);
        Assert.Contains("Restart the PC", result.Message);
        Assert.False(winget.Ran("uninstall") || winget.Ran("install"));
    }

    [Fact]
    public async Task A_take_over_whose_install_needs_a_restart_first_says_that_the_application_may_be_missing()
    {
        var winget = new FakeWinget { InstallExit = RestartFirst };

        var result = await InstallAsync(winget);

        Assert.True(winget.Ran("uninstall"));
        Assert.False(result.Success);
        Assert.Contains("Restart the PC", result.Message);
        Assert.Contains("may now be missing", result.Message);
        Assert.Equal(new OwedReinstall { WingetId = Id }, result.ReinstallOwed);
    }

    // ---------------------------------------------------------------- nothing is removed without a named installer

    private static readonly string GermanNone = Shown("Installationsprogramm:", "Kein anwendbares Installationsprogramm gefunden; weitere Details finden Sie in den Protokollen.");

    private static readonly string Hash = new('a', 64);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_that_names_no_installer_leaves_the_application_in_place(bool system)
    {
        var winget = new FakeWinget { Show = GermanNone };

        var result = await InstallAsync(winget, system ? ExecutionContextInfo.System : User);

        Assert.False(result.Success);
        Assert.Contains("left in place", result.Message);
        Assert.False(winget.Ran("uninstall") || winget.Ran("install"));
    }

    [Theory]
    [InlineData("Installationsprogramm:", "Installertyp: wix")]
    [InlineData("安装程序：", "安装程序类型：wix")]
    public async Task A_named_installer_counts_in_any_language(string heading, string type)
    {
        foreach (var context in new[] { ExecutionContextInfo.System, User })
        {
            var winget = new FakeWinget { Show = Shown(heading, type, $"SHA256: {Hash}") };

            var result = await InstallAsync(winget, context);

            Assert.True(result.Success, result.Message);
            Assert.True(winget.Ran("uninstall"));
        }
    }

    [Fact]
    public async Task In_a_users_session_a_portable_or_unreadable_type_does_not_count_in_any_language()
    {
        foreach (var show in new[] { Shown("Installationsprogramm:", "Installertyp: portable (zip)"), Shown("Installationsprogramm:", $"SHA256: {Hash}") })
        {
            var winget = new FakeWinget { Show = show, MsixShow = GermanNone };

            var result = await InstallAsync(winget, User);

            Assert.False(result.Success);
            Assert.Contains("left in place", result.Message);
            Assert.False(winget.Ran("uninstall"));
        }
    }

    [Fact]
    public async Task Without_the_take_over_an_unreadable_type_is_not_installed_over_the_copy()
    {
        var winget = new FakeWinget { UpgradeExit = WingetOutputParser.ExitNoApplicableUpgrade, Show = Shown("Installationsprogramm:", $"SHA256: {Hash}") };

        await InstallAsync(winget, User, replace: false);

        Assert.DoesNotContain(winget.Calls, c => c.StartsWith("install ", StringComparison.Ordinal) && c.Contains("--scope user"));
        Assert.Contains(winget.Calls, c => c.StartsWith("install ", StringComparison.Ordinal) && c.Contains("--installer-type msix"));
    }

    [Theory]
    [InlineData("Installer:\r\n  Installer Type: msix\r\n", true)]
    [InlineData("Tags:\r\n  exe\r\n  zip\r\n", false)]
    [InlineData("Release Notes:\r\n  Kind: exe\r\nInstaller:\r\n  Kein Installer\r\n", false)]   // only the last section is the installer's
    [InlineData("Installer:\r\n  Typ: msstore\r\n  Store: 9NBLGGH4NNS1\r\n", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void An_installer_is_named_by_its_type_url_or_hash(string? output, bool expected) =>
        Assert.Equal(expected, WingetProvider.NamesInstaller(output));

    [Fact]
    public void The_plan_needs_an_answer_that_names_an_installer()
    {
        Assert.Equal((false, null), WingetProvider.PlanSystemTakeOver(true, 0, GermanNone));
        Assert.Equal((false, null), WingetProvider.PlanSystemTakeOver(true, 0, ""));
        Assert.Equal((true, "msix"), WingetProvider.PlanSystemTakeOver(true, 0, Shown("Installationsprogramm:", "Installertyp: msix")));
        Assert.Equal((true, null), WingetProvider.PlanSystemTakeOver(true, 0, Shown("Installationsprogramm:", $"SHA256: {Hash}")));
        Assert.Equal((false, null), WingetProvider.PlanSystemTakeOver(true, 1, ""));
    }

    [Fact]
    public void An_installer_without_a_network_is_held_like_a_failed_download()
    {
        var result = WingetProvider.InterpretWingetExitCode(unchecked((int)0x8A150107));

        Assert.False(result.Success);
        Assert.True(result.NetworkUnavailable);
        Assert.DoesNotContain("could not be downloaded", result.Message);
    }
}
