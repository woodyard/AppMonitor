using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// WingetIncludeUnknown made the scan offer updates for packages whose installed version winget cannot tell, but winget was
/// never told: "winget upgrade" refuses such a package with "no applicable upgrade" (0x8A15002B) unless it gets
/// --include-unknown, and the agent took that for "already up to date". The fake winget follows winget-cli v1.30.320
/// (UpdateFlow.cpp, WorkflowBase.cpp); no such package was at hand to see it on a device.
/// </summary>
public class WingetIncludeUnknownTests
{
    private const string Id = "Vendor.SomeTool";

    private static readonly AppPolicy Tool = new() { AppId = "sometool", DisplayName = "Some Tool", WingetId = Id, Context = InstallContext.System };

    private static PendingUpdate Update(string installed = "Unknown") => new()
    {
        AppId = "sometool", DisplayName = "Some Tool", WingetId = Id, InstalledVersion = installed, AvailableVersion = "2.0.0",
        Source = UpdateSource.Winget, Context = InstallContext.System,
    };

    private static string Table(string version, string available = "2.0.0") =>
        $"{"Name",-12}{"Id",-18}{"Version",-10}{"Available",-11}Source\r\n{new string('-', 57)}\r\n{"Some Tool",-12}{Id,-18}{version,-10}{available,-11}winget\r\n";

    private sealed class FakeWinget
    {
        /// <summary>What winget lists after an install or upgrade that ran.</summary>
        public string VersionAfter { get; init; } = "Unknown";
        /// <summary>The upgrade finds no installer that suits the installed copy, flag or not.</summary>
        public bool NoSuitableInstaller { get; init; }
        public List<string> Calls { get; } = [];
        private bool _ran;

        public Task<ProcessRunResult> Run(string args, TimeSpan timeout, ExecutionContextInfo context, CancellationToken ct)
        {
            lock (Calls) Calls.Add(args);
            var included = args.Contains("--include-unknown");
            if (args.StartsWith("upgrade --id ", StringComparison.Ordinal))
            {
                if (!included || NoSuitableInstaller)
                    return Task.FromResult(new ProcessRunResult(WingetOutputParser.ExitNoApplicableUpgrade, "No available upgrade found.\r\n", string.Empty));
                _ran = true;
                return Task.FromResult(new ProcessRunResult(0, "Successfully installed\r\n", string.Empty));
            }
            if (args.StartsWith("upgrade", StringComparison.Ordinal))
                return Task.FromResult(new ProcessRunResult(0, included ? Table("Unknown") : "No installed package found matching input criteria.\r\n", string.Empty));
            if (args.StartsWith("list", StringComparison.Ordinal))
                return Task.FromResult(new ProcessRunResult(0, Table(_ran ? VersionAfter : "Unknown"), string.Empty));
            if (args.StartsWith("show ", StringComparison.Ordinal))
                return Task.FromResult(new ProcessRunResult(0,
                    $"Found Some Tool [{Id}]\r\nVersion: 2.0.0\r\nInstaller:\r\n  Installer Type: exe\r\n  Installer Url: https://example.invalid/tool.exe\r\n", string.Empty));
            // "winget install" does not know the flag and would refuse to run with it.
            if (args.StartsWith("install", StringComparison.Ordinal) && !included)
            {
                _ran = true;
                return Task.FromResult(new ProcessRunResult(0, "Successfully installed\r\n", string.Empty));
            }
            return Task.FromResult(new ProcessRunResult(1, "unexpected\r\n", string.Empty));
        }

        public string Upgrade => Calls.Single(c => c.StartsWith("upgrade --id ", StringComparison.Ordinal));
        public IEnumerable<string> Installs => Calls.Where(c => c.StartsWith("install ", StringComparison.Ordinal));
    }

    private static WingetProvider Provider(FakeWinget winget, bool includeUnknown = true, string? globalArgs = null) =>
        new(NullLogger<WingetProvider>.Instance, new ProviderOptions { WingetIncludeUnknown = includeUnknown, WingetGlobalArgs = globalArgs })
        {
            LookupRunner = winget.Run,
            InstallRunner = winget.Run,
        };

    private static Task<InstallResult> Install(WingetProvider provider, PendingUpdate update) =>
        provider.InstallAsync(Tool, update, ExecutionContextInfo.System, null, CancellationToken.None);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_scans_upgrade_listing_asks_for_unknown_versions_when_the_setting_is_on(bool setting)
    {
        var winget = new FakeWinget();
        var provider = Provider(winget, setting);
        await provider.PrepareScanAsync([Tool], ExecutionContextInfo.System, CancellationToken.None);
        var result = await provider.CheckAsync(Tool, null, ExecutionContextInfo.System, CancellationToken.None);

        var listing = winget.Calls.Single(c => c.StartsWith("upgrade", StringComparison.Ordinal));
        Assert.Equal(setting, listing.Contains(" --include-unknown"));
        Assert.All(winget.Calls.Where(c => c.StartsWith("list", StringComparison.Ordinal)), c => Assert.DoesNotContain("--include-unknown", c));
        Assert.Equal(setting, result.UpdateAvailable);
    }

    [Fact]
    public async Task A_package_of_unknown_version_is_upgraded_and_verified_by_the_version_winget_shows_afterwards()
    {
        var winget = new FakeWinget { VersionAfter = "2.0.0" };

        var result = await Install(Provider(winget), Update());

        Assert.True(result.Success, result.Message);
        Assert.False(result.NothingInstalled);
        Assert.Equal("2.0.0", result.InstalledVersion);
        Assert.Contains(" --include-unknown", winget.Upgrade);
        Assert.Empty(winget.Installs);
    }

    [Fact]
    public async Task An_install_whose_version_stays_unknown_says_that_it_was_not_verified()
    {
        var result = await Install(Provider(new FakeWinget()), Update());

        Assert.True(result.Success, result.Message);
        Assert.False(result.NothingInstalled);
        Assert.Equal("Unknown", result.InstalledVersion);
        Assert.Contains("could not be verified", result.Message);
    }

    [Fact]
    public async Task No_suitable_installer_is_not_taken_for_up_to_date_when_the_version_is_unknown()
    {
        var machine = await Install(Provider(new FakeWinget { NoSuitableInstaller = true }), Update());
        Assert.Equal((false, false), (machine.Success, machine.NothingInstalled));
        Assert.Contains("no applicable upgrade", machine.Message);

        // In the user's session it gets the same "install --force" as a known, older version.
        var winget = new FakeWinget { NoSuitableInstaller = true, VersionAfter = "2.0.0" };
        var update = Update();
        update.Context = InstallContext.User;
        var user = new ExecutionContextInfo { IsSystem = false, UserSid = "S-1-5-21-1-2-3-1001", SessionId = 1 };
        var result = await Provider(winget).InstallAsync(Tool, update, user, null, CancellationToken.None);
        Assert.NotEmpty(winget.Installs);
        Assert.All(winget.Installs, c => Assert.DoesNotContain("--include-unknown", c));
        Assert.Equal((true, false, "2.0.0"), (result.Success, result.NothingInstalled, result.InstalledVersion));
    }

    [Fact]
    public async Task Without_the_setting_nothing_is_installed_and_the_result_says_why()
    {
        var winget = new FakeWinget();

        var result = await Install(Provider(winget, includeUnknown: false), Update());

        Assert.DoesNotContain("--include-unknown", winget.Upgrade);
        Assert.Empty(winget.Installs);
        Assert.True(result.NothingInstalled);
        Assert.Contains("WingetIncludeUnknown", result.Message);
        Assert.DoesNotContain("up to date", result.Message);
    }

    [Fact]
    public async Task The_flag_is_neither_passed_for_a_known_version_nor_twice()
    {
        var known = new FakeWinget();
        await Install(Provider(known), Update("1.0.0"));
        Assert.DoesNotContain("--include-unknown", known.Upgrade);

        var configured = new FakeWinget { VersionAfter = "2.0.0" };
        await Install(Provider(configured, globalArgs: "--include-unknown"), Update());
        Assert.Equal(2, configured.Upgrade.Split("--include-unknown").Length);
    }
}
