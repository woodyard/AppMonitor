using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;
using Arkimentum.AppMonitor.Service;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// A winget id a tray agent resolved is kept when it looks like one, and installed for all users only when it is configured
/// or the service finds it to be the application itself; and only for a user who has the MSIX package.
/// </summary>
public sealed class WingetIdentityTests
{
    private const string UserSid = "S-1-5-21-1-2-3-1001";
    private const string Family = "Claude_pzs8sxrjxfjjc";

    private static readonly AppPolicy Claude = new()
    {
        AppId = "claude", DisplayName = "Claude", DetectDisplayNameRegex = "^Claude$", WingetId = "Anthropic.Claude;Anthropic.Claude.Desktop", Context = InstallContext.User,
    };

    [Theory]
    [InlineData("Anthropic.Claude")]
    [InlineData("Microsoft.WindowsAppRuntime.1.6")]
    [InlineData("Notepad++.Notepad++")]
    [InlineData("Adobe.Acrobat.Reader.64-bit")]
    [InlineData("7zip.7zip")]
    [InlineData("9NBLGGH4NNS1")]
    [InlineData("Vendor_X.App")]
    public void Package_ids_are_valid(string id) => Assert.True(WingetIdentity.IsValidId(id));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Vendor.App ")]
    [InlineData("Vendor.App\n")]
    [InlineData("Vendor.App --version 1")]
    [InlineData("--source")]
    [InlineData(".App")]
    [InlineData("Vendor.App;Vendor.Other")]
    [InlineData("Vendor.\"App")]
    [InlineData(@"ARP\Machine\X64\{0A1B}")]
    [InlineData(@"MSIX\Claude_1.0.0.0_x64__pzs8sxrjxfjjc")]
    [InlineData("Vendor.Äpp")]
    public void Anything_else_is_not(string? id) => Assert.False(WingetIdentity.IsValidId(id));

    [Fact]
    public void An_id_has_wingets_length_limit()
    {
        Assert.True(WingetIdentity.IsValidId(new string('a', WingetIdentity.MaxIdLength)));
        Assert.False(WingetIdentity.IsValidId(new string('a', WingetIdentity.MaxIdLength + 1)));
    }

    [Fact]
    public void A_reported_id_is_kept_when_it_looks_like_one_or_is_configured()
    {
        Assert.Equal("Anthropic.Claude.Beta", WingetIdentity.KeepReported(" Anthropic.Claude.Beta ", Claude.WingetId));
        Assert.Equal("Vendor.Äpp", WingetIdentity.KeepReported("Vendor.Äpp", "Vendor.App;Vendor.Äpp"));
        Assert.Null(WingetIdentity.KeepReported("Vendor.App --force", Claude.WingetId));
        Assert.Null(WingetIdentity.KeepReported(null, Claude.WingetId));
        Assert.Null(WingetIdentity.KeepReported("", null));
    }

    [Theory]
    [InlineData("Found Claude [Anthropic.Claude]", "Claude")]
    [InlineData("   - \r\n   \\ \r\nFound Windows App Runtime 1.6 [anthropic.claude]\r\nVersion: 1.6.9", "Windows App Runtime 1.6")]
    [InlineData("Fandt Claude [Anthropic.Claude]\r\nVersion: 2", "Claude")]
    [InlineData("Claude [Anthropic.Claude]", null)]
    [InlineData("Found Claude [Anthropic.Claude.Beta]", null)]
    [InlineData("No package found matching input criteria.", null)]
    [InlineData("", null)]
    public void The_shown_name_is_read_in_any_language(string output, string? name) => Assert.Equal(name, WingetIdentity.ShownName(output, "Anthropic.Claude"));

    private static async Task<(string? Refusal, List<string> Commands)> Refuse(string id, ProcessRunResult answer, AppPolicy? app = null, string? source = "winget")
    {
        var commands = new List<string>();
        var refusal = await WingetIdentity.RefuseAsync(app ?? Claude, id, source, null, (a, _) => { commands.Add(a); return Task.FromResult(answer); }, CancellationToken.None);
        return (refusal, commands);
    }

    private static ProcessRunResult Shows(string output, int exit = 0) => new(exit, output, string.Empty);

    [Fact]
    public async Task A_configured_id_needs_no_lookup()
    {
        var (refusal, commands) = await Refuse("anthropic.claude.desktop", Shows(""));
        Assert.Null(refusal);
        Assert.Empty(commands);
    }

    [Fact]
    public async Task Another_id_is_looked_up_exactly_and_accepted_by_the_applications_own_rule()
    {
        var (refusal, commands) = await Refuse("Anthropic.ClaudeApp", Shows("Found Claude [Anthropic.ClaudeApp]\r\nVersion: 2"));
        Assert.Null(refusal);
        Assert.Equal(["show --id Anthropic.ClaudeApp --exact --source winget --accept-source-agreements --disable-interactivity"], commands);
    }

    [Fact]
    public async Task Another_product_an_unknown_package_or_no_answer_is_refused()
    {
        Assert.Contains("'Other Tool', does not match", (await Refuse("Vendor.Other", Shows("Found Other Tool [Vendor.Other]"))).Refusal);
        Assert.Contains("winget shows no such package", (await Refuse("Vendor.Other", Shows("No package found matching input criteria.", unchecked((int)0x8A150014)))).Refusal);
        Assert.Contains("did not answer in time", (await Refuse("Vendor.Other", new ProcessRunResult(-1, "", "", TimedOut: true))).Refusal);
        Assert.Contains("winget.exe was not found", (await Refuse("Vendor.Other", new ProcessRunResult(-1, "", "", StartFailure: "winget.exe was not found"))).Refusal);
    }

    [Fact]
    public async Task Something_that_is_not_an_id_never_reaches_winget()
    {
        var (refusal, commands) = await Refuse("Vendor.App --override x", Shows("Found Claude [x]"));
        Assert.Contains("is not a winget id", refusal);
        Assert.Empty(commands);
    }

    [Fact]
    public void The_lookup_uses_the_configured_source_and_global_arguments() =>
        Assert.Equal("show --id A.B --exact --source \"my source\" --accept-source-agreements --disable-interactivity --proxy http://p",
            WingetIdentity.ShowArguments("A.B", " my source ", " --proxy http://p "));

    private static AppxProbeResult Probe(string? family, params AppxPackageUser[] users) =>
        new([new AppxPackageRegistration("Claude_2.37337.1.0_arm64__pzs8sxrjxfjjc", "2.37337.1.0", "Arm64", users, family)], [], []);

    [Fact]
    public void The_family_has_to_be_installed_for_the_very_user()
    {
        Assert.Null(UpdateCoordinator.RefuseUnregisteredFamily(Probe(Family, new AppxPackageUser("S-1-5-18", "Staged"), new AppxPackageUser(UserSid.ToLowerInvariant(), "Installed")), UserSid, Family.ToLowerInvariant()));
        Assert.Null(UpdateCoordinator.RefuseUnregisteredFamily(Probe(null, new AppxPackageUser(UserSid, "Installed")), UserSid, Family));

        const string notInstalled = "the package family 'Claude_pzs8sxrjxfjjc' is not installed for this user";
        Assert.Equal(notInstalled, UpdateCoordinator.RefuseUnregisteredFamily(Probe(Family, new AppxPackageUser(UserSid, "Staged")), UserSid, Family));
        Assert.Equal(notInstalled, UpdateCoordinator.RefuseUnregisteredFamily(Probe(Family, new AppxPackageUser("S-1-5-21-1-2-3-1002", "Installed")), UserSid, Family));
        Assert.Equal(notInstalled, UpdateCoordinator.RefuseUnregisteredFamily(Probe("Other_pzs8sxrjxfjjc", new AppxPackageUser(UserSid, "Installed")), UserSid, Family));
        Assert.Equal(notInstalled, UpdateCoordinator.RefuseUnregisteredFamily(new AppxProbeResult([], [], []), UserSid, Family));
        Assert.Equal(notInstalled, UpdateCoordinator.RefuseUnregisteredFamily(Probe(Family, new AppxPackageUser(UserSid, "Installed")), null, Family));
        Assert.Contains("could not be read (timed out)", UpdateCoordinator.RefuseUnregisteredFamily(AppxProbeResult.Failed("timed out"), UserSid, Family));
    }
}
