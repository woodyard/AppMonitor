using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Tray.Services;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>Per-user installs and downloads ahead use the proxy and the winget arguments of the scan that found the update.</summary>
public class UserProviderOptionsTests
{
    private const string Proxy = "http://proxy.example:8080";
    private const string Args = "--disable-interactivity";

    private static PendingUpdate Update() => new()
    {
        AppId = "app", DisplayName = "App", InstalledVersion = "1.0", AvailableVersion = "1.1",
        Source = UpdateSource.Winget, Context = InstallContext.User,
    };

    [Fact]
    public void Install_and_prefetch_carry_the_proxy_and_the_arguments()
    {
        var install = UserProviderOptions.ForInstall(
            new RunUserInstallMessage { Update = Update(), ProxyUrl = Proxy, WingetGlobalArgs = Args, TimeoutMinutes = 12 }, "d", "l");
        Assert.Equal(Proxy, install.ProxyUrl);
        Assert.Equal(Args, install.WingetGlobalArgs);
        Assert.Equal(TimeSpan.FromMinutes(12), install.InstallTimeout);
        Assert.True(install.WebSourcesEnabled);

        var prefetch = UserProviderOptions.ForPrefetch(
            new RunUserPrefetchMessage { Update = Update(), ProxyUrl = Proxy, WingetGlobalArgs = Args, TimeoutMinutes = 0 }, "d", "l");
        Assert.Equal(Proxy, prefetch.ProxyUrl);
        Assert.Equal(Args, prefetch.WingetGlobalArgs);
        Assert.Equal(TimeSpan.FromMinutes(1), prefetch.InstallTimeout);
        Assert.False(prefetch.WebSourcesEnabled);
    }

    [Fact]
    public void An_install_carries_the_setting_for_unknown_versions_and_an_older_service_means_off()
    {
        Assert.True(UserProviderOptions.ForInstall(new RunUserInstallMessage { Update = Update(), WingetIncludeUnknown = true }, "d", "l").WingetIncludeUnknown);
        Assert.False(UserProviderOptions.ForInstall(new RunUserInstallMessage { Update = Update() }, "d", "l").WingetIncludeUnknown);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Nothing_configured_or_an_older_service_means_neither(string? value)
    {
        var install = UserProviderOptions.ForInstall(new RunUserInstallMessage { Update = Update(), ProxyUrl = value, WingetGlobalArgs = value }, "d", "l");
        var prefetch = UserProviderOptions.ForPrefetch(new RunUserPrefetchMessage { Update = Update(), ProxyUrl = value, WingetGlobalArgs = value }, "d", "l");
        Assert.Null(install.ProxyUrl);
        Assert.Null(install.WingetGlobalArgs);
        Assert.Null(prefetch.ProxyUrl);
        Assert.Null(prefetch.WingetGlobalArgs);
    }
}
