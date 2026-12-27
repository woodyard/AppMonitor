using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Inventory;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Networking;
using Arkimentum.AppMonitor.Versioning;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Providers;

/// <summary>
/// Update provider for applications that are tracked directly on the vendor's web site: a version URL whose body
/// contains the current version (extracted with a regex) and a download URL built from that version.
/// </summary>
public sealed class WebProvider : IUpdateProvider, IDisposable
{
    /// <summary>User-Agent sent with every request, so vendors can identify the traffic.</summary>
    public const string UserAgent = "Arkimentum-AppMonitor/1.0";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(5);

    private readonly ILogger<WebProvider> _logger;
    private readonly ProviderOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHandler;

    /// <summary>Reads the installed version before and after an install; replaced by the tests.</summary>
    internal Func<AppPolicy, ExecutionContextInfo, string?> InstalledVersion { get; init; } = InstalledVersionReader.Read;

    /// <summary>How long an unchanged installed version is given to change after the installer has reported success.</summary>
    internal TimeSpan VersionChangeWait { get; init; } = TimeSpan.FromMinutes(1);
    internal TimeSpan VersionChangePoll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a download may stay silent before it fails, instead of holding the install turn until the install timeout.</summary>
    internal TimeSpan DownloadIdleTimeout { get; init; } = BodyReader.DefaultIdleTimeout;

    public WebProvider(ILogger<WebProvider> logger, ProviderOptions options, HttpMessageHandler? handler = null)
    {
        _logger = logger;
        _options = options;
        _ownsHandler = handler is null;
        _http = new HttpClient(handler ?? CreateHandler(options, logger), disposeHandler: _ownsHandler)
        {
            // Per-request timeouts are applied with linked CancellationTokenSources; this is the ceiling.
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        _http.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip, deflate");
    }

    public UpdateSource Source => UpdateSource.Web;

    private static HttpMessageHandler CreateHandler(ProviderOptions options, ILogger logger)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false,
        };
        if (ProxyAddress.Create(options.ProxyUrl, logger, useDefaultCredentials: true) is { } proxy)
        {
            handler.Proxy = proxy;
            handler.UseProxy = true;
        }
        return handler;
    }

    public async Task<UpdateCheckResult> CheckAsync(AppPolicy app, InstalledApp? installed, ExecutionContextInfo context, CancellationToken ct)
    {
        if (!_options.WebSourcesEnabled)
            return UpdateCheckResult.Failed(app.AppId, UpdateSource.Web, "web sources disabled by configuration");

        if (string.IsNullOrWhiteSpace(app.VersionUrl))
            return UpdateCheckResult.Failed(app.AppId, UpdateSource.Web, $"No VersionUrl configured for '{app.AppId}'.");

        // Installed version: an explicit file version wins over the Uninstall-key DisplayVersion.
        // With Context=auto the file counts only in the context it lies in (InstalledVersionReader.FileCounts).
        var installedVersion = InstalledVersionReader.FileVersion(app, context);
        var versionSource = installedVersion is null ? "registry" : $"file '{app.DetectFilePath}'";
        installedVersion ??= installed?.DisplayVersion;

        if (string.IsNullOrWhiteSpace(installedVersion))
        {
            _logger.LogDebug("{AppId}: not installed in the {Context} context (no DetectFilePath version and no inventory match).",
                app.AppId, context.Context);
            return UpdateCheckResult.NotInstalled(app.AppId, UpdateSource.Web) with { ResolvedContext = context.Context };
        }

        string body;
        try
        {
            body = await GetStringAsync(app.VersionUrl!, _options.CheckTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{AppId}: failed to fetch the version URL {Url}.", app.AppId, app.VersionUrl);
            return UpdateCheckResult.Failed(app.AppId, UpdateSource.Web, $"Failed to fetch '{app.VersionUrl}': {ex.Message}");
        }

        var extracted = ExtractVersion(body, app.VersionRegex);
        if (extracted is null)
        {
            _logger.LogWarning("{AppId}: version regex '{Regex}' did not match the response from {Url} ({Length} bytes).",
                app.AppId, app.VersionRegex, app.VersionUrl, body.Length);
            return UpdateCheckResult.Failed(app.AppId, UpdateSource.Web,
                $"Version regex '{app.VersionRegex}' did not match the response from '{app.VersionUrl}' ({body.Length} characters).");
        }

        var available = VersionComparer.Normalize(extracted);
        var updateAvailable = VersionComparer.IsNewer(available, installedVersion);

        // Per-user installs may need a different installer (e.g. VS Code User Setup).
        var useUser = context.Context == InstallContext.User;
        var urlTemplate = useUser && !string.IsNullOrWhiteSpace(app.UserDownloadUrl) ? app.UserDownloadUrl : app.DownloadUrl;
        var installerArgs = useUser && !string.IsNullOrWhiteSpace(app.UserInstallerArgs) ? app.UserInstallerArgs : app.InstallerArgs;
        var downloadUrl = ExpandPlaceholders(urlTemplate, available);

        var sha256 = app.Sha256;
        if (updateAvailable && string.IsNullOrWhiteSpace(sha256) && !string.IsNullOrWhiteSpace(app.Sha256Url))
        {
            (sha256, var problem) = await FetchSha256Async(app, available, downloadUrl, ct).ConfigureAwait(false);
            if (sha256 is null)
                return UpdateCheckResult.Failed(app.AppId, UpdateSource.Web, $"{available} is not offered: {problem}") with { ResolvedContext = context.Context };
        }

        _logger.LogDebug("{AppId}: installed {Installed} (from {VersionSource}), latest {Available} from {Url}; download {Download}.",
            app.AppId, installedVersion, versionSource, available, app.VersionUrl, downloadUrl ?? "<none>");

        return new UpdateCheckResult
        {
            AppId = app.AppId,
            Source = UpdateSource.Web,
            IsInstalled = true,
            InstalledVersion = installedVersion,
            AvailableVersion = available,
            UpdateAvailable = updateAvailable,
            DownloadUrl = downloadUrl,
            InstallerArgs = installerArgs,
            InstallerType = app.InstallerType,
            Sha256 = sha256,
            ResolvedContext = context.Context,
        };
    }

    public async Task<InstallResult> InstallAsync(AppPolicy app, PendingUpdate update, ExecutionContextInfo context, IProgress<string>? progress, CancellationToken ct)
    {
        if (!_options.WebSourcesEnabled)
            return InstallResult.Fail("web sources disabled by configuration");

        var url = update.DownloadUrl;
        if (string.IsNullOrWhiteSpace(url))
            return InstallResult.Fail($"No download URL for '{app.AppId}'.");

        // The hash the check found; an update recorded without one still gets it from the configured source.
        var expected = !string.IsNullOrWhiteSpace(update.Sha256) ? update.Sha256.Trim() : app.Sha256?.Trim();
        if (string.IsNullOrEmpty(expected) && !string.IsNullOrWhiteSpace(app.Sha256Url))
        {
            (expected, var problem) = await FetchSha256Async(app, update.AvailableVersion ?? string.Empty, url, ct).ConfigureAwait(false);
            if (expected is null) return InstallResult.Fail($"Not installed: {problem}");
        }

        // Installers run with high privileges: never fetch them over plain HTTP unless integrity is pinned by a SHA-256.
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(expected))
        {
            _logger.LogError("{AppId}: refusing to download installer over {Scheme} without a SHA-256 ({Url}).", app.AppId, uri.Scheme, url);
            return InstallResult.Fail($"Download URL for '{app.AppId}' is not HTTPS and no SHA-256 is configured; refusing to install.");
        }

        // Each download has a folder of its own, deleted when the install is over.
        RunFolder created;
        try
        {
            RunFolder.RemoveLeftovers(_options.DownloadDirectory, IsOwnLeftover);
            created = RunFolder.Create(_options.DownloadDirectory);
        }
        catch (Exception ex)
        {
            return InstallResult.Fail($"Cannot create the download directory '{_options.DownloadDirectory}': {ex.Message}");
        }

        using var folder = created;
        using var timeoutCts = new CancellationTokenSource(_options.InstallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        string file;
        FileStream held;
        try
        {
            (file, var hash) = await DownloadAsync(app, url!, update.InstallerType, folder, progress, linked.Token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(expected))
            {
                progress?.Report("Verifying download...");
                var actual = Convert.ToHexString(hash).ToLowerInvariant();
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogError("{AppId}: SHA-256 mismatch for {File}. Expected {Expected}, got {Actual}. The file will not be run.",
                        app.AppId, file, expected, actual);
                    return InstallResult.Fail($"SHA-256 verification failed for '{Path.GetFileName(file)}': expected {expected}, got {actual}." +
                        (context.IsSystem ? string.Empty
                            : " For an install in a user's context the hash must be the one of the UserDownloadUrl download: a Sha256 value applies to both downloads, a Sha256Url file may list both."));
                }
                _logger.LogDebug("{AppId}: SHA-256 verified ({Hash}).", app.AppId, actual);
            }
            // Held open for reading until the installer has ended, so what was downloaded and verified is what runs.
            held = await RunFolder.OpenVerifiedAsync(file, hash, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            return InstallResult.Fail($"Download of '{url}' timed out after {_options.InstallTimeout.TotalMinutes:0} minutes.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{AppId}: download of {Url} failed.", app.AppId, url);
            return InstallResult.Fail($"Download of '{url}' failed: {ex.Message}");
        }

        var before = ReadInstalledVersion(app, context);
        InstallResult result;
        await using (held.ConfigureAwait(false))
        {
            var runner = new InstallerRunner(_logger);
            var args = update.InstallerArgs ?? app.InstallerArgs;
            result = await runner.RunAsync(file, update.InstallerType, args, context, _options.InstallTimeout, progress, ct).ConfigureAwait(false);
        }
        return result.Success ? await VerifyVersionAsync(app, update, context, before, result, progress, ct).ConfigureAwait(false) : result;
    }

    /// <summary>
    /// Checks a reported success against the installed version, read as the check reads it. Tolerant on purpose, because
    /// an exit code of 0 is good evidence and not every installer has finished when it exits: a failure needs a reading
    /// before the install that agrees with the version the update was offered for, and the very same version, below the
    /// target, still there after <see cref="VersionChangeWait"/>. An install that a restart completes, a version that
    /// cannot be read and any version that moved all stay successes; a target that was not reached is offered again by the
    /// next check, and then the unchanged version counts.
    /// </summary>
    private async Task<InstallResult> VerifyVersionAsync(AppPolicy app, PendingUpdate update, ExecutionContextInfo context,
        string? before, InstallResult result, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("Checking the installed version...");
        var after = ReadInstalledVersion(app, context);
        var target = update.AvailableVersion;
        if (!result.RebootRequired && Known(before) && Known(target)
            && VersionComparer.Compare(before, update.InstalledVersion) == 0 && VersionComparer.IsNewer(target, before))
        {
            for (var waited = TimeSpan.Zero; Unchanged(after) && waited < VersionChangeWait; waited += VersionChangePoll)
            {
                await Task.Delay(VersionChangePoll, ct).ConfigureAwait(false);
                after = ReadInstalledVersion(app, context);
            }
            if (Unchanged(after))
            {
                _logger.LogError("{AppId}: the installer reported success (exit {ExitCode}), but the installed version is still {Version}.", app.AppId, result.ExitCode, after);
                return InstallResult.Fail($"The installer reported success (exit {result.ExitCode}), but {(string.IsNullOrWhiteSpace(app.DisplayName) ? app.AppId : app.DisplayName)} " +
                    $"is still at version {after} (expected {target}). If it finishes in the background, the next check will see it.", result.ExitCode);
            }
        }
        _logger.LogInformation("{AppId}: installed version after the install: {Version} (was {Before}, expected {Target}).", app.AppId, after ?? "<not readable>", before ?? "<not readable>", target);
        // Only a version that reached the target is a verification; the caller assumes the target for the rest.
        return Known(after) && Known(target) && VersionComparer.Compare(after, target) >= 0 ? result with { InstalledVersion = after } : result;

        bool Unchanged(string? now) => string.Equals(VersionComparer.Normalize(now), VersionComparer.Normalize(before), StringComparison.OrdinalIgnoreCase);
        static bool Known(string? version) => !VersionComparer.IsUnknown(version);
    }

    private string? ReadInstalledVersion(AppPolicy app, ExecutionContextInfo context)
    {
        try { return InstalledVersion(app, context); }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{AppId}: the installed version could not be read.", app.AppId);
            return null;
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Installers earlier releases downloaded directly into the download folder, and the partial downloads of
    /// <see cref="InstallerVersionProbe"/>. Only in a folder that is recognizably the agent's.
    /// </summary>
    private static bool IsOwnLeftover(FileSystemInfo entry) =>
        entry is FileInfo { DirectoryName: { } folder } && folder.Contains("Arkimentum", StringComparison.OrdinalIgnoreCase)
        && (InstallerExtensions.Contains(entry.Extension, StringComparer.OrdinalIgnoreCase)
            || (entry.Name.StartsWith("installer-head-", StringComparison.OrdinalIgnoreCase) && entry.Extension.Equals(".bin", StringComparison.OrdinalIgnoreCase)));

    private static readonly string[] InstallerExtensions = [".exe", ".msi", ".msix", ".appx", ".msixbundle", ".appxbundle"];

    /// <summary>Applies the version regex; prefers a group named "version", then group 1, then the whole match.</summary>
    public static string? ExtractVersion(string body, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        if (string.IsNullOrWhiteSpace(pattern)) return null;

        Match m;
        try
        {
            m = Regex.Match(body, pattern, RegexOptions.CultureInvariant | RegexOptions.Multiline, RegexTimeout);
        }
        catch (ArgumentException) { return null; }   // invalid pattern
        catch (RegexMatchTimeoutException) { return null; }

        if (!m.Success) return null;

        var named = m.Groups["version"];
        if (named.Success && named.Value.Length > 0) return named.Value.Trim();
        if (m.Groups.Count > 1 && m.Groups[1].Success && m.Groups[1].Value.Length > 0) return m.Groups[1].Value.Trim();
        return m.Value.Trim();
    }

    /// <summary>
    /// Expands the download-URL placeholders: <c>{version}</c>, <c>{version_nodots}</c> (26.03 -&gt; 2603),
    /// <c>{version_underscore}</c> (26.03 -&gt; 26_03), <c>{version_major}</c> and <c>{version_major_minor}</c>.
    /// </summary>
    public static string? ExpandPlaceholders(string? template, string version)
    {
        if (string.IsNullOrWhiteSpace(template)) return template;
        var v = VersionComparer.Normalize(version);
        var parts = v.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var major = parts.Length > 0 ? parts[0] : v;
        var majorMinor = parts.Length > 1 ? $"{parts[0]}.{parts[1]}" : major;

        return template
            .Replace("{version_nodots}", v.Replace(".", string.Empty), StringComparison.OrdinalIgnoreCase)
            .Replace("{version_underscore}", v.Replace('.', '_'), StringComparison.OrdinalIgnoreCase)
            .Replace("{version_major_minor}", majorMinor, StringComparison.OrdinalIgnoreCase)
            .Replace("{version_major}", major, StringComparison.OrdinalIgnoreCase)
            .Replace("{version}", v, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Picks the SHA-256 out of a checksum file. When the file lists several hashes, the line mentioning
    /// <paramref name="downloadFileName"/> wins; otherwise the first 64-hex token is used.
    /// </summary>
    public static string? ExtractSha256(string text, string? downloadFileName)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var hex = new Regex("(?<![0-9A-Fa-f])[0-9A-Fa-f]{64}(?![0-9A-Fa-f])", RegexOptions.CultureInvariant, RegexTimeout);

        if (!string.IsNullOrWhiteSpace(downloadFileName))
        {
            foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!line.Contains(downloadFileName, StringComparison.OrdinalIgnoreCase)) continue;
                var lm = hex.Match(line);
                if (lm.Success) return lm.Value.ToLowerInvariant();
            }
        }

        var m = hex.Match(text);
        return m.Success ? m.Value.ToLowerInvariant() : null;
    }

    /// <summary>
    /// The hash from the configured <c>Sha256Url</c>, or null and why there is none. Someone who configured a hash source
    /// wants verified downloads, so without the hash there is no update.
    /// </summary>
    private async Task<(string? Hash, string? Problem)> FetchSha256Async(AppPolicy app, string version, string? downloadUrl, CancellationToken ct)
    {
        var url = ExpandPlaceholders(app.Sha256Url, version)!;
        try
        {
            var text = await GetStringAsync(url, _options.CheckTimeout, ct).ConfigureAwait(false);
            var name = Uri.TryCreate(downloadUrl, UriKind.Absolute, out var download) ? Path.GetFileName(download.AbsolutePath) : null;
            if (ExtractSha256(text, name) is { } hash) return (hash, null);
            _logger.LogWarning("{AppId}: no SHA-256 found in {Url}.", app.AppId, url);
            return (null, $"the response from the configured Sha256Url '{url}' contains no SHA-256, so the download cannot be verified.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{AppId}: failed to fetch the SHA-256 file {Url}.", app.AppId, url);
            var reason = ex is OperationCanceledException ? "the request timed out" : ex.Message;
            return (null, $"the configured Sha256Url '{url}' could not be fetched ({reason}), so the download cannot be verified.");
        }
    }

    private async Task<string> GetStringAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        _logger.LogDebug("GET {Url}", url);
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
    }

    /// <summary>Downloads the installer into <paramref name="folder"/> as a new file and returns its path and SHA-256.</summary>
    private async Task<(string Path, byte[] Sha256)> DownloadAsync(AppPolicy app, string url, InstallerType type, RunFolder folder, IProgress<string>? progress, CancellationToken ct)
    {
        _logger.LogInformation("{AppId}: downloading {Url}", app.AppId, url);
        progress?.Report("Downloading...");

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var fileName = ResolveFileName(response, url, app.AppId, type);
        var path = Path.Combine(folder.FullPath, fileName);

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long written = 0;
        var total = response.Content.Headers.ContentLength;
        await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
        {
            var buffer = new byte[128 * 1024];
            var lastReported = -1;
            int read;
            while ((read = await BodyReader.ReadAsync(source, buffer, DownloadIdleTimeout, ct).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                sha256.AppendData(buffer, 0, read);
                written += read;
                if (progress is null) continue;
                if (total is > 0)
                {
                    var percent = (int)(written * 100 / total.Value);
                    if (percent / 5 != lastReported / 5)
                    {
                        lastReported = percent;
                        progress.Report($"Downloading {fileName}: {percent}%");
                    }
                }
                else if (written / (5 * 1024 * 1024) != lastReported)
                {
                    lastReported = (int)(written / (5 * 1024 * 1024));
                    progress.Report($"Downloading {fileName}: {written / (1024 * 1024)} MB");
                }
            }
        }

        _logger.LogInformation("{AppId}: downloaded {Bytes:N0} bytes to {Path}", app.AppId, written, path);
        if (written == 0) throw new IOException($"The download from '{url}' was empty.");
        return (path, sha256.GetHashAndReset());
    }

    /// <summary>
    /// The local name of a download: the server's (Content-Disposition, then the final URL) as far as
    /// <see cref="SafeInstallerName"/> accepts it, otherwise one made from the AppId.
    /// </summary>
    public static string ResolveFileName(HttpResponseMessage response, string requestUrl, string appId, InstallerType type)
    {
        var cd = response.Content.Headers.ContentDisposition;
        var finalUri = response.RequestMessage?.RequestUri ?? new Uri(requestUrl);
        return SafeInstallerName(cd?.FileNameStar ?? cd?.FileName, type)
               ?? SafeInstallerName(Uri.UnescapeDataString(Path.GetFileName(finalUri.AbsolutePath)), type)
               ?? (SafeName(appId) is { } safeId
                   ? safeId + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
                   : "arkimentum-update-" + Guid.NewGuid().ToString("N")) + ExtensionsOf(type)[0];
    }

    /// <summary>The extensions an installer of each type can have; the first is the one the agent gives it.</summary>
    private static string[] ExtensionsOf(InstallerType type) => type switch
    {
        InstallerType.Msi => [".msi"],
        InstallerType.Msix => [".msix", ".msixbundle", ".appx", ".appxbundle"],
        _ => [".exe"],
    };

    private const int MaxFileNameLength = 120;

    /// <summary>
    /// <paramref name="name"/> as a file name for an installer of <paramref name="type"/>, or null when it is not one: no
    /// extension of that type, nothing recognizable left, or a device name. The name comes from the server and ends up in the
    /// command line of the install, which runs as SYSTEM, so only ASCII letters, digits, ".", "_" and "-" are kept; the
    /// rest becomes "_". Pure.
    /// </summary>
    internal static string? SafeInstallerName(string? name, InstallerType type) =>
        SafeName(name) is { } safe
        && ExtensionsOf(type).Contains(Path.GetExtension(safe), StringComparer.OrdinalIgnoreCase)
        && Path.GetFileNameWithoutExtension(safe).Any(char.IsAsciiLetterOrDigit)
            ? safe : null;

    private static string? SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        // The last part only: a hostile name may bring a path.
        var last = Path.GetFileName(name.Trim().Trim('"')).Trim();
        var safe = string.Concat(last.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_'));
        if (safe.Length > MaxFileNameLength) safe = safe[^MaxFileNameLength..];   // the end has the version and the extension
        safe = safe.Trim('.');
        return safe.Any(char.IsAsciiLetterOrDigit) && !IsDeviceName(safe) ? safe : null;
    }

    /// <summary>Whether Windows reads the name as a device ("con", "nul.exe", "com1.setup.exe"): the part before the first dot counts.</summary>
    private static bool IsDeviceName(string name)
    {
        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
               || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]));
    }

    public void Dispose() => _http.Dispose();
}
