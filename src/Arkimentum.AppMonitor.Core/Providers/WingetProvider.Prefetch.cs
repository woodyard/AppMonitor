using System.Diagnostics;
using System.Security.Cryptography;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Models;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Providers;

public sealed partial class WingetProvider
{
    /// <summary>The <c>WinGet</c> temp folders winget downloads into; null = <see cref="InstallProgressTracker.DefaultWingetTempRoots"/>. Tests set their own.</summary>
    internal IReadOnlyList<string>? WingetTempRoots { get; init; }

    /// <summary>Where the agent's own download folder is created; null = this process's temp folder. Tests set their own.</summary>
    internal string? PrefetchStagingRoot { get; init; }

    /// <summary>
    /// Downloads the installer of <paramref name="update"/> ahead of its install, so the application has to be closed only
    /// once the installer is on disk (see <see cref="WingetPrefetch"/> for winget's mechanism). The same selection as the
    /// install: the first candidate id (the one the scan resolved), the update's available version, its source, the
    /// context's scope (<c>--scope machine</c> as SYSTEM, <c>--scope user</c> in a user's session - what the upgrade passes)
    /// and the selecting part of the configured arguments (<see cref="WingetPrefetch.SelectionArguments"/>). First
    /// <c>winget show</c> for that selection: an MSIX or Store installer is not downloaded ahead
    /// (<see cref="WingetPrefetch.IsStreamedInstaller"/>), and its SHA-256 checks the file. Then <c>winget download</c> into a
    /// folder of the agent's own, and the installer is moved into winget's <c>&lt;id&gt;.&lt;version&gt;</c> download folder
    /// under its SHA-256. Never throws for a winget or file failure; the result says what happened, and a failure leaves no
    /// file behind. <c>winget upgrade</c> prefers an installer of the installed copy's type, which <c>download</c> does not
    /// know: when it selects another installer, the file is simply not used (the coordinator deletes it after the install).
    /// </summary>
    public async Task<InstallerPrefetchResult> PrefetchInstallerAsync(AppPolicy app, PendingUpdate update, ExecutionContextInfo context,
        IProgress<string>? progress, CancellationToken ct)
    {
        if (!_options.WingetEnabled) return InstallerPrefetchResult.Skip("winget is disabled by configuration");
        if (update.Source != UpdateSource.Winget) return InstallerPrefetchResult.Skip("not a winget update");

        var candidates = SplitIds(update.WingetId).Concat(SplitIds(update.WingetIdAlternatives)).Concat(SplitIds(app.WingetId))
            .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (candidates.Count == 0) return InstallerPrefetchResult.Skip("no winget id");
        var wingetId = candidates[0];
        var version = update.AvailableVersion;
        if (!WingetPrefetch.IsNameableVersion(version)) return InstallerPrefetchResult.Skip($"the available version '{version}' cannot name a download");

        var winget = LocateWinget(context);
        if (winget is null) return InstallerPrefetchResult.Fail("winget.exe was not found on this machine.");
        var sourceName = FirstNonEmpty(update.WingetSourceName, app.WingetSourceName, "winget");
        var selection = WingetPrefetch.SelectionArguments(update.WingetExtraArgs ?? app.WingetExtraArgs);
        return await DownloadAheadAsync(app, winget, wingetId, version!, sourceName, ScopeArgument(context), selection, context, progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The download behind <see cref="PrefetchInstallerAsync"/>, and of the take-over before it removes anything: the
    /// installer winget selects for <paramref name="wingetId"/> at <paramref name="version"/> with <paramref name="scope"/>
    /// (the install step's scope or installer-type filter) and <paramref name="selection"/>.
    /// </summary>
    private async Task<InstallerPrefetchResult> DownloadAheadAsync(AppPolicy app, string winget, string wingetId, string version, string sourceName, string scope,
        string? selection, ExecutionContextInfo context, IProgress<string>? progress, CancellationToken ct)
    {
        // Which installer winget selects, and its hash.
        var show = await RunInstallProcessAsync(winget,
            WingetPrefetch.ShowArguments(wingetId, version, sourceName, scope, selection, _options.WingetGlobalArgs),
            _options.CheckTimeout, null, context, ct).ConfigureAwait(false);
        if (!show.Started) return InstallerPrefetchResult.Fail(show.StartFailure!);
        if (show.TimedOut) return InstallerPrefetchResult.Fail($"winget show timed out after {_options.CheckTimeout.TotalSeconds:0} s.");
        if (show.ExitCode != 0 || IsNoApplicableInstaller(show.ExitCode, show.CombinedOutput))
        {
            var network = InstallFailureClassifier.NetworkErrorCode(show.ExitCode, show.CombinedOutput) is not null;
            return InstallerPrefetchResult.Fail($"winget show for '{wingetId}' {version} exited with 0x{show.ExitCode:X8}: {show.LastLines()}", show.ExitCode, network);
        }
        var installerType = ParseInstallerType(show.CombinedOutput);
        if (WingetPrefetch.IsStreamedInstaller(installerType))
            return InstallerPrefetchResult.Skip($"winget installs the '{installerType}' installer of '{wingetId}' without downloading it first");
        var expectedHash = WingetPrefetch.ParseInstallerSha256(show.CombinedOutput);

        var staging = Path.Combine(PrefetchStagingRoot ?? Path.GetTempPath(), WingetPrefetch.StagingFolderName, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return InstallerPrefetchResult.Fail($"Cannot create the download folder '{staging}': {ex.Message}");
        }

        var verified = false;
        try
        {
            // A little slack: the folder's time is the file system's, the clock is this process's.
            var startedUtc = DateTime.UtcNow.AddSeconds(-5);
            var sw = Stopwatch.StartNew();
            _logger.LogInformation("{AppId}: downloading the installer of '{WingetId}' {Version} ahead of the install ({Type}, {Context} scope) using {Winget} as {Identity}.",
                app.AppId, wingetId, version, installerType ?? "type unknown", context.Context, winget, Native.ImpersonationGuard.DescribeCurrentIdentity());
            var lastLine = string.Empty;
            var run = await RunInstallProcessAsync(winget,
                WingetPrefetch.DownloadArguments(wingetId, version, sourceName, scope, selection, staging, _options.WingetGlobalArgs),
                _options.InstallTimeout,
                line =>
                {
                    var condensed = Condense(line);
                    if (condensed is null || condensed == lastLine) return;
                    lastLine = condensed;
                    progress?.Report(condensed);
                },
                context, ct).ConfigureAwait(false);

            if (!run.Started) return InstallerPrefetchResult.Fail(run.StartFailure!);
            if (run.TimedOut) return InstallerPrefetchResult.Fail($"winget download timed out after {_options.InstallTimeout.TotalMinutes:0} minutes and was terminated.", -1);
            if (run.ExitCode != 0)
            {
                if (InstallFailureClassifier.NetworkErrorCode(run.ExitCode, run.CombinedOutput) is { } code)
                    return InstallerPrefetchResult.Fail(
                        $"The network was unavailable, so the installer could not be downloaded ({InstallFailureClassifier.DescribeNetworkError(code)}; winget exit 0x{run.ExitCode:X8}).",
                        run.ExitCode, network: true);
                return InstallerPrefetchResult.Fail($"winget download of '{wingetId}' {version} failed with 0x{run.ExitCode:X8}: {run.LastLines()}", run.ExitCode);
            }

            var file = FindDownloadedInstaller(staging, WingetPrefetch.ParseDownloadedPath(run.CombinedOutput));
            // winget checked the hash itself before it reported success; the file only cannot be told apart from others.
            if (file is null) return DownloadedOnly($"winget download of '{wingetId}' {version} reported success, but no installer is in '{staging}'.");

            string hash;
            long bytes;
            await using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
            {
                bytes = stream.Length;
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            }
            if (expectedHash is not null && !string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase))
                return InstallerPrefetchResult.Fail($"The downloaded installer's SHA-256 {hash} is not the manifest's {expectedHash}.");

            verified = true;
            var folderName = WingetPrefetch.TempFolderName(wingetId, version);
            var folder = WingetPrefetch.ResolveTempFolder(WingetTempRoots ?? InstallProgressTracker.DefaultWingetTempRoots(), folderName, startedUtc);
            if (folder is null)
                return DownloadedOnly($"winget's download folder '{folderName}' was not found under its temp folders, so the install could not find the installer there; it downloads it itself.");

            var target = Path.Combine(folder, hash);
            File.Move(file, target, overwrite: true);
            _logger.LogInformation("{AppId}: the installer of '{WingetId}' {Version} ({Size} bytes) is ready in {Path} after {Elapsed:F0} s; winget's install uses it instead of downloading again.",
                app.AppId, wingetId, version, bytes, target, sw.Elapsed.TotalSeconds);
            return new InstallerPrefetchResult
            {
                Success = true,
                FilePath = target,
                WingetId = wingetId,
                Version = version,
                InstallerType = installerType,
                Bytes = bytes,
                Message = $"{InstallProgressFeedSize(bytes)} in {sw.Elapsed.TotalSeconds:F0} s",
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var message = $"The downloaded installer could not be put where winget looks for it: {ex.Message}";
            return verified ? DownloadedOnly(message) : InstallerPrefetchResult.Fail(message);
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogDebug(ex, "Could not delete {Folder}", staging); }
        }

        static InstallerPrefetchResult DownloadedOnly(string message)
        {
            var result = InstallerPrefetchResult.Fail(message);
            result.Downloaded = true;
            return result;
        }
    }

    /// <summary>
    /// The installer <c>winget download</c> left in <paramref name="staging"/>: the path its "Installer downloaded" line named
    /// when that is in the folder, else the one file directly in it that is not the exported manifest (<c>.yaml</c>). Null
    /// when there is no such file or there are several.
    /// </summary>
    internal static string? FindDownloadedInstaller(string staging, string? reported)
    {
        var root = Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (reported is not null)
        {
            try
            {
                var full = Path.GetFullPath(reported);
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full)) return full;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        var files = Directory.EnumerateFiles(staging)
            .Where(f => !f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return files.Count == 1 ? files[0] : null;
    }

    private static string InstallProgressFeedSize(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024)} MB" : $"{Math.Max(1, bytes / 1024)} KB";
}
