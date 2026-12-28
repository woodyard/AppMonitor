using System.Net;
using System.Net.Http;
using Arkimentum.AppMonitor.Cloud;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// A connection that goes silent in the middle of a download. HttpClient's own timeout ends with the headers, so without
/// a limit on the silence the reads would wait for ever, with the install turn or the scan lock in their hands. The
/// caller's own time limit (<see cref="Guard"/>) is what would end such a test, and with another exception than expected.
/// </summary>
public sealed class StalledDownloadTests : IDisposable
{
    private static readonly TimeSpan Idle = TimeSpan.FromMilliseconds(500);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "Arkimentum.AppMonitor.Tests", Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _guard = new(TimeSpan.FromSeconds(30));

    private CancellationToken Guard => _guard.Token;

    public void Dispose()
    {
        _guard.Dispose();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private static LoopbackServer Silent() => new((_, stream, ct) => LoopbackServer.StallAsync(stream, ct));

    private static CloudClient Client(LoopbackServer server, TimeSpan idle) =>
        new(NullLogger<CloudClient>.Instance, server.Url) { DownloadIdleTimeout = idle };

    [Fact]
    public async Task A_package_download_that_goes_silent_fails_with_a_reason()
    {
        using var server = Silent();
        using var client = Client(server, Idle);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => client.DownloadAsync(server.Url + "/agent.zip", Path.Combine(_folder, "agent.zip"), null, Guard));

        Assert.Equal("The download stalled: no data arrived for 0.5 seconds.", ex.Message);
    }

    [Fact]
    public async Task Cancelling_a_silent_download_stays_a_cancellation()
    {
        using var server = Silent();
        using var client = Client(server, TimeSpan.FromMinutes(5));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadAsync(server.Url + "/agent.zip", Path.Combine(_folder, "agent.zip"), null, cancel.Token));
    }

    [Fact]
    public async Task A_slow_download_that_still_moves_goes_on()
    {
        // Longer than the limit altogether, but never silent for nearly as long.
        var idle = TimeSpan.FromSeconds(4);
        using var server = new LoopbackServer(async (_, stream, ct) =>
        {
            await LoopbackServer.HeadersAsync(stream, "200 OK", 12, ct);
            for (var i = 0; i < 12; i++)
            {
                await stream.WriteAsync(new byte[] { 7 }, ct);
                await stream.FlushAsync(ct);
                await Task.Delay(400, ct);
            }
        });
        using var client = Client(server, idle);
        var file = Path.Combine(_folder, "agent.zip");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        await client.DownloadAsync(server.Url + "/agent.zip", file, null, Guard);

        Assert.Equal(12, new FileInfo(file).Length);
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) > idle);
    }

    [Fact]
    public async Task The_installer_probe_gives_up_on_a_server_that_goes_silent()
    {
        using var server = Silent();
        var read = InstallerVersionProbe.CreateReader(null, Idle);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => read(new Uri(server.Url + "/setup.exe"), 64 * 1024, Guard));
        Assert.Contains("stalled", ex.Message);
        // No answer, so the install goes ahead as without the probe.
        Assert.Null(await InstallerVersionProbe.ReadVersionAsync(server.Url + "/setup.exe", _folder, read, Guard));
        Assert.Equal(["/setup.exe", "/setup.exe"], server.Requests);
    }

    [Fact]
    public async Task The_installer_probe_has_a_time_limit_of_its_own_and_still_obeys_the_callers()
    {
        // A reader that is never silent for long enough, and never done.
        InstallerVersionProbe.RangeReader endless = async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };

        Assert.Null(await InstallerVersionProbe.ReadVersionAsync("https://example.test/setup.exe", _folder, endless, Guard, TimeSpan.FromMilliseconds(200)));

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InstallerVersionProbe.ReadVersionAsync("https://example.test/setup.exe", _folder, endless, cancel.Token, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task A_web_install_whose_download_goes_silent_fails_and_leaves_nothing_behind()
    {
        using var server = Silent();
        using var provider = new WebProvider(NullLogger<WebProvider>.Instance, new ProviderOptions { DownloadDirectory = _folder }) { DownloadIdleTimeout = Idle };
        var update = new PendingUpdate
        {
            AppId = "demo", DisplayName = "Demo", Source = UpdateSource.Web, InstalledVersion = "1.0", AvailableVersion = "2.0",
            DownloadUrl = server.Url + "/demo.exe", InstallerType = InstallerType.Exe, Sha256 = new string('a', 64),
        };

        var result = await provider.InstallAsync(new AppPolicy { AppId = "demo", DisplayName = "Demo", Source = UpdateSource.Web }, update, ExecutionContextInfo.System, null, Guard);

        Assert.False(result.Success);
        Assert.Contains("The download stalled", result.Message);
        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }
}
