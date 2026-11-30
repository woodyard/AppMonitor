using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Arkimentum.AppMonitor.Providers;

/// <summary>
/// The rules of downloading a winget installer ahead of its install, so the user is asked to close the application only
/// once the installer is on disk. Pure (apart from <see cref="ResolveTempFolder"/>, which reads directories, and
/// <see cref="DeleteInstaller"/>), so every rule is testable.
/// <para>
/// The mechanism, from winget-cli's <c>Workflows/DownloadFlow.cpp</c> (<c>DownloadInstaller</c> runs
/// <c>CheckForExistingInstaller</c> first, for install, upgrade and download alike): winget looks in
/// <c>Runtime::GetPathTo(Temp) / GetPathPart(manifest)</c> - <c>&lt;temp&gt;\WinGet\&lt;id&gt;.&lt;version&gt;</c> for a
/// packaged winget (a user's), <c>&lt;temp&gt;\WinGet\defaultState\&lt;id&gt;.&lt;version&gt;</c> for an unpackaged one
/// (SYSTEM's; temp is <c>C:\Windows\SystemTemp</c> on current Windows) - for a file named by the selected installer's
/// SHA-256 (or by its URL's file name), and when its hash matches it logs "Existing installer file hash matches. Will use
/// existing installer." and downloads nothing. <c>winget download</c> downloads into that very folder under the hash name,
/// verifies it, and then moves it to its <c>-d</c> folder as <c>{name}_{version}_..._{type}[_{locale}].ext</c> next to an
/// exported manifest (<c>.yaml</c>). So the agent downloads into a folder of its own and moves the installer back into
/// winget's folder under its SHA-256. Seen on this machine (winget 1.30, jqlang.jq 1.8.2): the second
/// <c>winget download</c> printed "Successfully verified installer hash" without a "Downloading" line.
/// </para>
/// </summary>
public static partial class WingetPrefetch
{
    /// <summary>The folder (under the temp directory of the process that runs winget) the agent downloads into before the move.</summary>
    public const string StagingFolderName = "Arkimentum.AppMonitor.Prefetch";

    private static readonly char[] IllegalPathChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    /// <summary>
    /// winget's name for a package's download folder, <c>&lt;id&gt;.&lt;version&gt;</c> made path-safe the way winget's
    /// <c>Utility::MakeSuitablePathPart</c> does: control characters and <c>&lt;&gt;:"/\|?*</c> become <c>_</c>, as does a
    /// final dot (also one left after trailing spaces are cut), and a name of more than 255 characters becomes the SHA-256
    /// of the candidate. Observed: <c>Git.Git.2.56.1</c>, <c>Google.Chrome.EXE.145.0.7632.160</c>.
    /// </summary>
    public static string TempFolderName(string wingetId, string version)
    {
        var candidate = $"{wingetId}.{version}";
        if (new System.Globalization.StringInfo(candidate).LengthInTextElements > 255) return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(candidate)));

        var sb = new StringBuilder(candidate.Length);
        foreach (var c in candidate) sb.Append(c < 32 || Array.IndexOf(IllegalPathChars, c) >= 0 ? '_' : c);
        if (sb.Length > 0 && sb[^1] == '.') sb[^1] = '_';
        var result = sb.ToString().TrimEnd(' ');
        if (result.EndsWith('.')) result = result[..^1] + "_";
        return result;
    }

    /// <summary>
    /// The part of an application's configured winget arguments (<c>WingetExtraArgs</c>) that selects the installer, which
    /// the download must share with the install: <c>--installer-type</c>, <c>--architecture</c>/<c>-a</c> and
    /// <c>--locale</c>, with their value (also in the <c>--name=value</c> form). Everything else - <c>--custom</c>,
    /// <c>--override</c>, <c>--force</c>, an install location - concerns the installer's run and is not passed to
    /// <c>winget download</c>, which would refuse an argument it does not know. Null when nothing selects.
    /// </summary>
    public static string? SelectionArguments(string? extraArgs)
    {
        if (string.IsNullOrWhiteSpace(extraArgs)) return null;
        var tokens = Tokenize(extraArgs);
        var kept = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (IsSelectionName(t))
            {
                if (i + 1 < tokens.Count && !tokens[i + 1].StartsWith('-')) { kept.Add(t); kept.Add(tokens[++i]); }
                continue;
            }
            var eq = t.IndexOf('=');
            if (eq > 0 && t.StartsWith("--", StringComparison.Ordinal) && IsSelectionName(t[..eq])) kept.Add(t);
        }
        return kept.Count == 0 ? null : string.Join(' ', kept);
    }

    private static bool IsSelectionName(string token) =>
        token.Equals("--installer-type", StringComparison.OrdinalIgnoreCase)
        || token.Equals("--architecture", StringComparison.OrdinalIgnoreCase)
        || token.Equals("-a", StringComparison.Ordinal)
        || token.Equals("--locale", StringComparison.OrdinalIgnoreCase);

    /// <summary>Splits an argument string at whitespace outside double quotes; the quotes stay in the tokens.</summary>
    private static List<string> Tokenize(string arguments)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var c in arguments)
        {
            if (c == '"') quoted = !quoted;
            if (!quoted && char.IsWhiteSpace(c))
            {
                if (current.Length > 0) { tokens.Add(current.ToString()); current.Clear(); }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    /// <summary>
    /// Whether <paramref name="version"/> can name a download: known, and not a column winget cut short ("1.2.3…"). Pure.
    /// </summary>
    public static bool IsNameableVersion(string? version) =>
        !string.IsNullOrWhiteSpace(version)
        && !Versioning.VersionComparer.IsUnknown(version)
        && !version.Contains('…') && !version.EndsWith("...", StringComparison.Ordinal)
        && version.IndexOfAny(['<', '>']) < 0;

    /// <summary>
    /// Whether winget installs an installer of this type (<c>winget show</c>'s "Installer Type") without downloading it
    /// first, or not as a file at all: an MSIX package with a signature hash is streamed into the deployment API, and a
    /// Microsoft Store package is fetched by the Store. Downloading those ahead would only cost the bandwidth. Pure.
    /// </summary>
    public static bool IsStreamedInstaller(string? installerType) =>
        installerType is not null
        && (WingetProvider.IsMsixInstallerType(installerType) || installerType.Contains("msstore", StringComparison.OrdinalIgnoreCase));

    /// <summary>"Installer SHA256: 9f0e..." of <c>winget show</c>, lower case; null when absent or not a hash.</summary>
    public static string? ParseInstallerSha256(string? showOutput)
    {
        if (string.IsNullOrWhiteSpace(showOutput)) return null;
        foreach (var raw in showOutput.Split('\n'))
        {
            var m = ShaLine().Match(raw.Trim());
            if (m.Success) return m.Groups["hash"].Value.ToLowerInvariant();
        }
        return null;
    }

    [GeneratedRegex(@"^Installer\s+SHA256:\s*(?<hash>[0-9a-fA-F]{64})\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ShaLine();

    /// <summary>The path in winget download's "Installer downloaded: &lt;path&gt;" line; null when there is none.</summary>
    public static string? ParseDownloadedPath(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        const string label = "Installer downloaded:";
        foreach (var raw in WingetOutputParser.CleanLines(output))
        {
            var line = raw.Trim();
            var at = line.IndexOf(label, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            var path = line[(at + label.Length)..].Trim().Trim('"');
            return path.Length == 0 ? null : path;
        }
        return null;
    }

    /// <summary>True for a file name that is a SHA-256 in hex: the only kind of file the agent leaves in (and deletes from) winget's folder.</summary>
    public static bool IsHashName(string? fileName) => fileName is { Length: 64 } && HashName().IsMatch(fileName);

    [GeneratedRegex("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex HashName();

    /// <summary>
    /// winget's download folder <paramref name="folderName"/> (see <see cref="TempFolderName"/>) that the download just used:
    /// among <paramref name="roots"/> (the <c>WinGet</c> temp folders, see <c>InstallProgressTracker.DefaultWingetTempRoots</c>)
    /// and their <c>*State</c> subfolders, the existing one written last, provided it was written at or after
    /// <paramref name="notBeforeUtc"/> (winget creates it and writes the installer into it during the download; an older one
    /// is a leftover of another winget). Null when there is none - then the agent cannot tell where winget would look.
    /// </summary>
    public static string? ResolveTempFolder(IReadOnlyList<string> roots, string folderName, DateTime notBeforeUtc)
    {
        DirectoryInfo? best = null;
        foreach (var root in Install.InstallProgressTracker.SearchRoots(roots))
        {
            try
            {
                var dir = new DirectoryInfo(Path.Combine(root, folderName));
                if (!dir.Exists || dir.LastWriteTimeUtc < notBeforeUtc) continue;
                if (best is null || dir.LastWriteTimeUtc > best.LastWriteTimeUtc) best = dir;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return best?.FullName;
    }

    /// <summary>
    /// The <c>winget download</c> arguments for one installer: the id exactly, the version, the source, the context's scope
    /// filter, the selection arguments, no dependencies (they are installed by the install itself, and winget's dependency
    /// check runs there), into <paramref name="downloadDirectory"/>. Pure, so the command line is testable.
    /// </summary>
    public static string DownloadArguments(string wingetId, string version, string? sourceName, string scopeFilter, string? selection,
        string downloadDirectory, string? globalArgs)
    {
        var args = new StringBuilder()
            .Append("download --id ").Append(Quote(wingetId))
            .Append(" --exact --version ").Append(Quote(version));
        if (!string.IsNullOrWhiteSpace(sourceName)) args.Append(" --source ").Append(Quote(sourceName));
        args.Append(scopeFilter);
        if (!string.IsNullOrWhiteSpace(selection)) args.Append(' ').Append(selection.Trim());
        args.Append(" --skip-dependencies --download-directory ").Append(Quote(downloadDirectory))
            .Append(" --accept-package-agreements --accept-source-agreements --disable-interactivity");
        if (!string.IsNullOrWhiteSpace(globalArgs)) args.Append(' ').Append(globalArgs.Trim());
        return args.ToString();
    }

    /// <summary>The <c>winget show</c> arguments for the same installer selection as <see cref="DownloadArguments"/>.</summary>
    public static string ShowArguments(string wingetId, string version, string? sourceName, string scopeFilter, string? selection, string? globalArgs)
    {
        var args = new StringBuilder()
            .Append("show --id ").Append(Quote(wingetId))
            .Append(" --exact --version ").Append(Quote(version));
        if (!string.IsNullOrWhiteSpace(sourceName)) args.Append(" --source ").Append(Quote(sourceName));
        args.Append(scopeFilter);
        if (!string.IsNullOrWhiteSpace(selection)) args.Append(' ').Append(selection.Trim());
        args.Append(" --accept-source-agreements --disable-interactivity");
        if (!string.IsNullOrWhiteSpace(globalArgs)) args.Append(' ').Append(globalArgs.Trim());
        return args.ToString();
    }

    private static string Quote(string value) =>
        value.IndexOfAny([' ', '\t', '"']) >= 0 ? "\"" + value.Replace("\"", "\\\"") + "\"" : value;

    /// <summary>
    /// Whether <paramref name="path"/> is an installer the agent may have put into winget's download folder: a SHA-256-named
    /// file in a package folder directly under one of <paramref name="roots"/> or under one of their <c>*State</c> subfolders
    /// (<c>&lt;root&gt;\&lt;id&gt;.&lt;version&gt;\&lt;sha256&gt;</c>, <c>&lt;root&gt;\defaultState\&lt;id&gt;.&lt;version&gt;\&lt;sha256&gt;</c>).
    /// A process deletes only such a path under its own winget temp folders - the tray in the user's session for a per-user
    /// download, the service for SYSTEM's - so a path that came over the pipe can never point it anywhere else. Pure.
    /// </summary>
    public static bool IsOwnInstallerPath(string? path, IReadOnlyList<string> roots)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsHashName(Path.GetFileName(path))) return false;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        if (full.Contains(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        var package = Path.GetDirectoryName(full);
        var parent = package is null ? null : Path.GetDirectoryName(package);
        if (parent is null) return false;
        foreach (var root in roots)
        {
            string r;
            try { r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (string.Equals(parent, r, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(Path.GetDirectoryName(parent), r, StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(parent).EndsWith("State", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Deletes an installer the agent downloaded ahead, and winget's folder for it when that is left empty. Only a file whose
    /// name is a SHA-256 (<see cref="IsHashName"/>) is touched - the name the agent gave it; once winget has used it, it has
    /// renamed it and owns it. Returns true when the file was there and is gone. Never throws.
    /// </summary>
    public static bool DeleteInstaller(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsHashName(Path.GetFileName(path))) return false;
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            var folder = Path.GetDirectoryName(path);
            if (folder is not null && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
