using System.Net;
using System.Net.Http;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Networking;
using Arkimentum.AppMonitor.Prerequisites;
using Arkimentum.AppMonitor.Providers;
using Arkimentum.AppMonitor.Service.Update;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// A ProxyUrl nobody can use must cost the proxy, not the agent: it used to fail every scan, and the client that fetches the
/// corrected configuration could not be created either.
/// </summary>
public class ProxyAddressTests
{
    public static TheoryData<string> Unusable =>
    [
        "proxy1:8080;proxy2:8080", "http=proxy1:8080", "http=proxy1:8080;https=proxy2:8080", "http://", "proxy1, proxy2", "PROXY proxy1:8080",
        "proxy1:99999", "proxy1:0", "a b", "//proxy1:8080", "ftp://proxy1:21", "file:///c:/proxy.pac", "socks5://proxy1",
    ];

    [Theory]
    [InlineData("proxy1:8080", "http://proxy1:8080/")]
    [InlineData("  proxy.contoso.com:8080 ", "http://proxy.contoso.com:8080/")]
    [InlineData("http://proxy1", "http://proxy1/")]
    [InlineData("https://proxy1:8443", "https://proxy1:8443/")]
    [InlineData("socks5://proxy1:1080", "socks5://proxy1:1080/")]
    [InlineData("[::1]:3128", "http://[::1]:3128/")]
    [InlineData("10.0.0.1:3128", "http://10.0.0.1:3128/")]
    public void A_single_address_is_used_as_WebProxy_reads_it(string value, string expected)
    {
        Assert.Equal(expected, ProxyAddress.Parse(value)!.AbsoluteUri);
        Assert.Equal(new WebProxy(value.Trim()).Address, ProxyAddress.Create(value)!.Address);
        Assert.False(ProxyAddress.Create(value)!.UseDefaultCredentials);
        Assert.True(ProxyAddress.Create(value, useDefaultCredentials: true)!.UseDefaultCredentials);
    }

    [Theory]
    [MemberData(nameof(Unusable))]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Anything_else_means_the_system_proxy(string? value)
    {
        Assert.Null(ProxyAddress.Parse(value));
        Assert.Null(ProxyAddress.Create(value, NullLogger.Instance));
    }

    [Theory]
    [MemberData(nameof(Unusable))]
    public async Task No_client_of_the_agent_fails_because_of_an_unusable_value(string value)
    {
        using (new CloudClient(NullLogger<CloudClient>.Instance, "https://cloud.example.test", value)) { }
        using (new WebProvider(NullLogger<WebProvider>.Instance, new ProviderOptions { ProxyUrl = value })) { }
        using (new ReleaseFeed(NullLogger.Instance, null, value)) { }

        using var server = new LoopbackServer(async (_, stream, ct) =>
        {
            await LoopbackServer.HeadersAsync(stream, "200 OK", 3, ct);
            await stream.WriteAsync("abc"u8.ToArray(), ct);
        });
        Assert.Equal("abc"u8.ToArray(), await InstallerVersionProbe.CreateReader(value)(new Uri(server.Url + "/setup.exe"), 3, CancellationToken.None));
        Assert.Equal(3, await InstallProgressTracker.CreateContentLengthResolver(value)(server.Url + "/setup.exe", CancellationToken.None));
    }

    [Fact]
    public void An_unusable_value_is_logged_once_and_never_with_its_password()
    {
        var log = new Warnings();
        var host = "p" + Guid.NewGuid().ToString("N")[..8];
        string plain = $"{host}:8080;{host}:8081", secret = $"http://user:Passw0rd@{host}:8080;http://user:Passw0rd@{host}:8081";

        for (var i = 0; i < 3; i++) ProxyAddress.Create(plain, log);
        ProxyAddress.Create(plain);                       // nobody listens: must not use up the warning of another caller
        for (var i = 0; i < 3; i++) ProxyAddress.Create(secret, log);
        ProxyAddress.Create($"{host}:8080", log);

        Assert.Equal(2, log.Lines.Count);
        Assert.Contains("ProxyUrl", log.Lines[0]);
        Assert.Contains(plain, log.Lines[0]);
        Assert.Contains("ProxyUrl", log.Lines[1]);
        Assert.DoesNotContain("Passw0rd", log.Lines[1]);
    }

    [Fact]
    public void A_caller_without_a_log_leaves_the_warning_to_the_next_one()
    {
        var log = new Warnings();
        var value = "x=" + Guid.NewGuid().ToString("N");
        ProxyAddress.Create(value);
        ProxyAddress.Create(value, log);
        Assert.Single(log.Lines);
    }

    [Theory]
    [InlineData("http://user:Passw0rd@proxy1:8080/path", "http://proxy1:8080")]
    [InlineData("user:Passw0rd@proxy1:8080", "http://proxy1:8080")]
    [InlineData("http://user:Pass@w0rd@proxy1:8080", "value not shown, it may contain credentials")]
    [InlineData("http=proxy1:8080", "'http=proxy1:8080'")]
    public void A_description_never_has_the_credentials(string value, string expected) => Assert.Equal(expected, ProxyAddress.Describe(value));

    [Theory]
    [InlineData("proxy1:8080", " -ProxyUrl http://proxy1:8080/")]       // [uri]"proxy1:8080" would be a URI of the scheme "proxy1"
    [InlineData("http://proxy1:8080", " -ProxyUrl http://proxy1:8080/")]
    [InlineData("http://user:Passw0rd@proxy1:8080", " -ProxyUrl http://proxy1:8080/")]
    [InlineData("https://proxy1:8443", "")]                             // Windows PowerShell knows http proxies only
    [InlineData("proxy1:8080;proxy2:8080", "")]
    [InlineData("http=proxy1:8080", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void The_repair_script_gets_a_proxy_it_can_use_or_none(string? value, string expected) =>
        Assert.EndsWith(@"-WorkDir C:\work" + expected, PrerequisiteManager.RepairArguments(@"C:\work\repair.ps1", @"C:\work", value));

    [Theory]
    [MemberData(nameof(Unusable))]
    public void Publishing_an_unusable_value_is_refused_by_name(string value)
    {
        var document = new SettingsDocument();
        document.Global["ProxyUrl"] = SettingValue.From(value);
        Assert.StartsWith("'ProxyUrl' is not a usable proxy address", Assert.Single(document.Validate()));
    }

    private sealed class Warnings : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Assert.Equal(LogLevel.Warning, level);
            Lines.Add(formatter(state, exception));
        }
    }
}
