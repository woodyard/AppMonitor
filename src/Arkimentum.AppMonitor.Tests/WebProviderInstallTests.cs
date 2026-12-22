using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Inventory;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// A web install from download to the version check. The "installer" is a copy of cmd.exe that only exits with the code
/// its arguments name.
/// </summary>
public sealed class WebProviderInstallTests : IDisposable
{
    private static readonly byte[] Installer = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
    private static readonly string InstallerHash = Convert.ToHexString(SHA256.HashData(Installer)).ToLowerInvariant();
    private static readonly ExecutionContextInfo User = new() { IsSystem = false, SessionId = 1, UserSid = "S-1-5-21-1-2-3-1001" };

    private readonly string _downloads = Path.Combine(Path.GetTempPath(), "Arkimentum.AppMonitor.Tests", Guid.NewGuid().ToString("N"));
    private readonly List<string> _requests = [];
    private Func<string?> _version = () => null;
    private Func<HttpResponseMessage> _hashFile = () => new(HttpStatusCode.NotFound);

    public void Dispose()
    {
        try { Directory.Delete(_downloads, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private WebProvider Provider() => new(NullLogger<WebProvider>.Instance, new ProviderOptions { DownloadDirectory = _downloads }, new Handler(this))
    {
        InstalledVersion = (_, _) => _version(),
        VersionChangeWait = TimeSpan.FromMilliseconds(60),
        VersionChangePoll = TimeSpan.FromMilliseconds(20),
    };

    private sealed class Handler(WebProviderInstallTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            test._requests.Add(path);
            var response = path.EndsWith("version", StringComparison.Ordinal) ? new(HttpStatusCode.OK) { Content = new StringContent("version 2.0") }
                : path.EndsWith("sums", StringComparison.Ordinal) ? test._hashFile()
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Installer) };
            if (path.EndsWith(".exe", StringComparison.Ordinal))
                response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "demo-setup.exe" };
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static readonly AppPolicy App = new()
    {
        AppId = "demo", DisplayName = "Demo", Source = UpdateSource.Web,
        VersionUrl = "https://example.test/version", VersionRegex = @"version ([\d.]+)", DownloadUrl = "https://example.test/demo-{version}.exe",
    };

    private static PendingUpdate Update(int exitCode = 0, string? sha256 = null) => new()
    {
        AppId = "demo", DisplayName = "Demo", Source = UpdateSource.Web, InstalledVersion = "1.0", AvailableVersion = "2.0",
        DownloadUrl = "https://example.test/demo-2.0.exe", InstallerType = InstallerType.Exe, InstallerArgs = $"/c exit {exitCode}", Sha256 = sha256,
    };

    private Task<InstallResult> InstallAsync(PendingUpdate? update = null, AppPolicy? app = null, ExecutionContextInfo? context = null) =>
        Provider().InstallAsync(app ?? App, update ?? Update(), context ?? ExecutionContextInfo.System, null, CancellationToken.None);

    private bool Downloaded => _requests.Any(r => r.EndsWith(".exe", StringComparison.Ordinal));

    // ---------------------------------------------------------------- the download

    [Fact]
    public async Task The_installer_runs_from_a_folder_of_its_own_held_open_and_is_deleted_afterwards()
    {
        Directory.CreateDirectory(_downloads);
        var sameName = Path.Combine(_downloads, "demo-setup.exe");
        File.WriteAllText(sameName, "somebody else's");
        string? running = null;
        Exception? replaced = null;
        var reads = 0;
        _version = () =>
        {
            if (reads++ > 0) return "2.0";
            running = Directory.GetFiles(_downloads, "demo-setup.exe", SearchOption.AllDirectories).Single(f => f != sameName);
            replaced = Record.Exception(() => File.WriteAllText(running, "changed"));
            return "1.0";
        };

        var result = await InstallAsync(Update(sha256: InstallerHash.ToUpperInvariant()));

        Assert.True(result.Success, result.Message);
        Assert.Equal("2.0", result.InstalledVersion);
        Assert.True(Guid.TryParseExact(Path.GetFileName(Path.GetDirectoryName(running)), "N", out _));
        Assert.IsType<IOException>(replaced);
        Assert.Equal([sameName], Directory.GetFileSystemEntries(_downloads));
        Assert.Equal("somebody else's", File.ReadAllText(sameName));
    }

    [Fact]
    public async Task Old_leftovers_go_before_the_next_download_recent_and_foreign_files_stay()
    {
        Directory.CreateDirectory(_downloads);
        string Leave(string name, int days)
        {
            var path = Path.Combine(_downloads, name);
            File.WriteAllText(path, "x");
            File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-days));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-days));
            return path;
        }
        string[] old = [Leave("old-setup.exe", 3), Leave("old.msi", 3), Leave($"installer-head-{Guid.NewGuid():N}.bin", 3)];
        string[] kept = [Leave("new-setup.exe", 0), Leave("notes.txt", 3)];

        await InstallAsync();

        Assert.All(old, f => Assert.False(File.Exists(f)));
        Assert.All(kept, f => Assert.True(File.Exists(f)));
    }

    // ---------------------------------------------------------------- the hash

    public static TheoryData<bool, string> HashFiles => new() { { false, "could not be fetched" }, { true, "contains no SHA-256" } };

    [Theory]
    [MemberData(nameof(HashFiles))]
    public async Task Without_the_hash_of_a_configured_source_there_is_no_update(bool answers, string reason)
    {
        _hashFile = () => answers ? Text("<html>moved</html>") : new(HttpStatusCode.NotFound);
        var app = App with { Sha256Url = "https://example.test/{version}/sums" };

        var check = await Provider().CheckAsync(app, new InstalledApp { DisplayName = "Demo", DisplayVersion = "1.0" }, ExecutionContextInfo.System, CancellationToken.None);
        Assert.False(check.UpdateAvailable);
        Assert.Contains(reason, check.Error);
        Assert.Contains("https://example.test/2.0/sums", check.Error);

        // An update recorded without a hash, by a release that let it pass.
        var result = await InstallAsync(app: app);
        Assert.False(result.Success);
        Assert.Contains(reason, result.Message);
        Assert.False(Downloaded);
    }

    [Fact]
    public async Task An_update_recorded_without_a_hash_is_verified_with_the_configured_source()
    {
        var app = App with { Sha256Url = "https://example.test/{version}/sums" };

        _hashFile = () => Text($"{new string('0', 64)}  demo-2.0.exe");
        Assert.Contains("SHA-256 verification failed", (await InstallAsync(app: app)).Message);

        _hashFile = () => Text($"{InstallerHash}  demo-2.0.exe");
        Assert.True((await InstallAsync(app: app)).Success);
    }

    [Fact]
    public async Task An_application_that_is_up_to_date_needs_no_hash()
    {
        var check = await Provider().CheckAsync(App with { Sha256Url = "https://example.test/sums" },
            new InstalledApp { DisplayName = "Demo", DisplayVersion = "2.0" }, ExecutionContextInfo.System, CancellationToken.None);

        Assert.Null(check.Error);
        Assert.True(check.IsInstalled);
        Assert.DoesNotContain("/sums", _requests);
    }

    [Fact]
    public async Task A_mismatch_in_a_users_context_says_which_download_the_hash_must_be_of()
    {
        Assert.Contains("UserDownloadUrl", (await InstallAsync(Update(sha256: new string('0', 64)), context: User)).Message);
        Assert.DoesNotContain("UserDownloadUrl", (await InstallAsync(Update(sha256: new string('0', 64)))).Message);
    }

    // ---------------------------------------------------------------- the version afterwards

    /// <summary>The version before the install, then one reading after the other; the last one stays.</summary>
    private void Versions(params string?[] readings)
    {
        var next = 0;
        _version = () => readings[Math.Min(next++, readings.Length - 1)];
    }

    [Fact]
    public async Task An_unchanged_version_is_not_reported_as_installed()
    {
        Versions("1.0");

        var result = await InstallAsync();

        Assert.False(result.Success);
        Assert.Contains("still at version 1.0 (expected 2.0)", result.Message);
    }

    [Fact]
    public async Task An_installer_that_finishes_a_little_later_is_a_success()
    {
        Versions("1.0", "1.0", "1.0", "2.0");

        var result = await InstallAsync();

        Assert.True(result.Success, result.Message);
        Assert.Equal("2.0", result.InstalledVersion);
    }

    [Theory]
    [InlineData(0, "1.0", null)]      // cannot be read afterwards
    [InlineData(0, null, null)]       // could not be read before either
    [InlineData(0, "1.0", "1.5")]     // moved, not to the target: the next check offers the target again
    [InlineData(0, "0.9", "0.9")]     // not the version the update was offered for: this reading does not follow the application
    [InlineData(3010, "1.0", "1.0")]  // a restart completes it
    public async Task Anything_less_than_an_unchanged_version_stays_a_success(int exitCode, string? before, string? after)
    {
        Versions(before, after);

        var result = await InstallAsync(Update(exitCode));

        Assert.True(result.Success, result.Message);
        Assert.Null(result.InstalledVersion);
        Assert.Equal(exitCode == 3010, result.RebootRequired);
    }

    [Fact]
    public async Task A_failed_installer_keeps_its_own_message()
    {
        Versions("1.0");

        var result = await InstallAsync(Update(5));

        Assert.False(result.Success);
        Assert.Equal(5, result.ExitCode);
        Assert.DoesNotContain("still at version", result.Message);
    }

    // ---------------------------------------------------------------- whose install a file is

    [Theory]
    [InlineData(@"C:\Program Files\Demo\demo.exe", true, false)]
    [InlineData(@"D:\Tools\demo.exe", true, false)]
    [InlineData(@"C:\Users\Public\Demo\demo.exe", true, false)]
    [InlineData(@"C:\Users\anna\AppData\Local\Demo\demo.exe", false, true)]
    [InlineData(@"c:\users\ANNA\demo.exe", false, true)]
    [InlineData(@"C:\Users\anna2\demo.exe", false, false)]          // another user's
    [InlineData(@"C:\Program Files\..\Users\anna\demo.exe", false, true)]
    [InlineData("", false, false)]
    public void With_context_auto_the_files_location_decides(string file, bool system, bool user)
    {
        var app = App with { Context = InstallContext.Auto, DetectFilePath = file };

        Assert.Equal(system, InstalledVersionReader.FileCounts(app, isSystem: true, @"C:\Users", @"C:\WINDOWS\system32\config\systemprofile"));
        Assert.Equal(user, InstalledVersionReader.FileCounts(app, isSystem: false, @"C:\Users", @"C:\Users\anna"));
    }

    [Fact]
    public void A_configured_context_takes_the_file_wherever_it_is()
    {
        Assert.True(InstalledVersionReader.FileCounts(App with { Context = InstallContext.User, DetectFilePath = @"C:\Program Files\Demo\demo.exe" }, false, @"C:\Users", @"C:\Users\anna"));
        Assert.True(InstalledVersionReader.FileCounts(App with { Context = InstallContext.System, DetectFilePath = @"C:\Users\anna\demo.exe" }, true, @"C:\Users", ""));
    }

    [Fact]
    public async Task With_context_auto_a_file_of_the_computer_is_not_a_users_install()
    {
        var app = App with { Context = InstallContext.Auto, DetectFilePath = @"%SystemRoot%\System32\cmd.exe" };

        Assert.True((await Provider().CheckAsync(app, null, ExecutionContextInfo.System, CancellationToken.None)).IsInstalled);
        Assert.False((await Provider().CheckAsync(app, null, User, CancellationToken.None)).IsInstalled);
        // The registry entry of that user still counts.
        var registered = await Provider().CheckAsync(app, new InstalledApp { DisplayName = "Demo", DisplayVersion = "1.0" }, User, CancellationToken.None);
        Assert.Equal("1.0", registered.InstalledVersion);
    }

    // ---------------------------------------------------------------- the detection rule

    [Fact]
    public void Only_an_empty_name_rule_leaves_the_publisher_alone_to_decide()
    {
        InstalledApp[] inventory = [new() { DisplayName = "Demo", Publisher = "Vendor" }, new() { DisplayName = "Other", Publisher = "Vendor" }];
        int Matches(string? name, string? publisher) =>
            InstalledAppScanner.Match(new AppPolicy { AppId = "demo", DisplayName = "Demo", DetectDisplayNameRegex = name, DetectPublisherRegex = publisher }, inventory).Count;

        Assert.Equal(2, Matches(null, "^Vendor$"));
        Assert.Equal(1, Matches("^Demo$", "^Vendor$"));
        Assert.Equal(0, Matches("^Demo(", "^Vendor$"));   // an invalid pattern matches nothing
        Assert.Equal(0, Matches("^Demo(", null));
        Assert.Equal(1, Matches("^Demo$", "^Vendor("));   // an invalid publisher pattern is ignored
    }
}
