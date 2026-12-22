using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Arkimentum.AppMonitor.Providers;

/// <summary>
/// Reads a failed install's exit code, winget's output and the installer's own log for the failures that say nothing about
/// the update itself (devices, 2026-11-12..30): the network was gone during the download, the installer refused to run while
/// processes used its files, or the uninstaller of the installed version (which winget runs first for packages with
/// <c>UpgradeBehavior: uninstallPrevious</c>) failed. Pure apart from <see cref="ReadLogTail"/>, so every rule is testable
/// with the texts the devices reported.
/// </summary>
public static partial class InstallFailureClassifier
{
    // ---------------------------------------------------------------- network

    /// <summary>
    /// WinINet/WinHTTP and Winsock errors that mean the device could not reach the download server at that moment, as
    /// HRESULTs (0x8007xxxx). An allowlist, not the whole 12xxx range: certificate and protocol errors (an invalid CA, a
    /// bad date, an unsupported scheme) do not go away by waiting, and those stay plain failures. Seen on H-PARALLELSVM (a
    /// Parallels VM that sleeps and loses its network), November 2026: 0x80072EE7, 0x80072EFD, 0x80072EFE, 0x80072EFF,
    /// 0x80072F19 for Chrome, Acrobat Reader, Firefox, Git and Claude. winget's own code for an installer that found no
    /// network is among them.
    /// </summary>
    public static readonly IReadOnlyDictionary<int, string> NetworkErrors = new Dictionary<int, string>
    {
        [unchecked((int)0x80072EE2)] = "the connection timed out",                                 // ERROR_INTERNET_TIMEOUT (12002)
        [unchecked((int)0x80072EE7)] = "the server name could not be resolved",                    // ERROR_INTERNET_NAME_NOT_RESOLVED (12007)
        [unchecked((int)0x80072EFD)] = "no connection to the server could be made",                // ERROR_INTERNET_CANNOT_CONNECT (12029)
        [unchecked((int)0x80072EFE)] = "the connection to the server ended abnormally",            // ERROR_INTERNET_CONNECTION_ABORTED (12030)
        [unchecked((int)0x80072EFF)] = "the connection to the server was reset",                   // ERROR_INTERNET_CONNECTION_RESET (12031)
        [unchecked((int)0x80072F19)] = "the certificate revocation server could not be reached",   // ERROR_INTERNET_SEC_CERT_REV_FAILED (12057)
        [unchecked((int)0x80072F78)] = "the server's response was cut off",                        // ERROR_WINHTTP_INVALID_SERVER_RESPONSE (12152)
        [unchecked((int)0x80072745)] = "the connection was aborted",                               // WSAECONNABORTED (10053)
        [unchecked((int)0x80072746)] = "the connection was reset",                                 // WSAECONNRESET (10054)
        [unchecked((int)0x8007274C)] = "the connection timed out",                                 // WSAETIMEDOUT (10060)
        [unchecked((int)0x80072751)] = "the server could not be reached",                          // WSAEHOSTUNREACH (10065)
        [unchecked((int)0x80072AF9)] = "the server name could not be resolved",                    // WSAHOST_NOT_FOUND (11001)
        [ExitInstallerNoNetwork] = "it needs an internet connection",
        [unchecked((int)0x80D02002)] = "the download made no progress",                           // DO_E_DOWNLOAD_NO_PROGRESS (Delivery Optimization)
    };

    /// <summary>
    /// winget's "This application requires internet connectivity. Connect to a network then try again" (0x8A150107,
    /// APPINSTALLER_CLI_ERROR_INSTALL_NO_NETWORK): the download worked, but the installer fetches more itself and could not.
    /// </summary>
    public const int ExitInstallerNoNetwork = unchecked((int)0x8A150107);

    [GeneratedRegex(@"0x(?<hex>[0-9a-fA-F]{8})\b", RegexOptions.CultureInvariant)]
    private static partial Regex HexCodeRegex();

    /// <summary>
    /// The network error a failed winget run ended with: winget's own exit code ("InternetOpenUrl() failed. 0x80072ee7"), or
    /// the code an installer passed on ("Installer failed with exit code: 0x80072eff", an MSIX that streams its payload).
    /// Null for a success and for every other failure. Pure.
    /// </summary>
    public static int? NetworkErrorCode(int exitCode, string? output)
    {
        if (exitCode == 0) return null;
        if (NetworkErrors.ContainsKey(exitCode)) return exitCode;
        if (string.IsNullOrWhiteSpace(output)) return null;
        foreach (Match m in HexCodeRegex().Matches(output))
        {
            if (!int.TryParse(m.Groups["hex"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)) continue;
            if (NetworkErrors.ContainsKey(code)) return code;
        }
        return null;
    }

    /// <summary>Whether a failed winget run could not reach the download server (see <see cref="NetworkErrorCode"/>).</summary>
    public static bool IsNetworkFailure(int exitCode, string? output) => NetworkErrorCode(exitCode, output) is not null;

    /// <summary>"0x80072EE7, the server name could not be resolved", for messages.</summary>
    public static string DescribeNetworkError(int code) =>
        NetworkErrors.TryGetValue(code, out var text) ? $"0x{code:X8}, {text}" : $"0x{code:X8}";

    // ---------------------------------------------------------------- the previous version's uninstaller

    /// <summary>
    /// winget's "running the uninstall command failed" (0x8A150030, APPINSTALLER_CLI_ERROR_EXEC_UNINSTALL_COMMAND_FAILED). In an
    /// upgrade or install it comes from the removal of the installed version that a package with
    /// <c>UpgradeBehavior: uninstallPrevious</c> asks for before its installer runs. Windows ADK on H-PARALLELSVM, ten times
    /// (November 2026): "Starting package uninstall... | Uninstall failed with exit code: 2148077575" (0x80091007).
    /// </summary>
    public const int ExitUninstallCommandFailed = unchecked((int)0x8A150030);

    [GeneratedRegex(@"Uninstall\s+failed\s+with\s+exit\s+code:\s*(?<code>0x[0-9a-fA-F]+|-?\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UninstallExitRegex();

    /// <summary>
    /// Whether an upgrade or install failed because the installed version's uninstaller failed: winget's exit code
    /// <see cref="ExitUninstallCommandFailed"/>, or its "Uninstall failed with exit code" line with another failing code.
    /// Pure. Never for a success.
    /// </summary>
    public static bool IsPreviousUninstallFailure(int exitCode, string? output) =>
        exitCode != 0 && (exitCode == ExitUninstallCommandFailed || UninstallerExitCode(output) is not null);

    /// <summary>The uninstaller's own exit code from winget's "Uninstall failed with exit code: N" line, or null. Pure.</summary>
    public static long? UninstallerExitCode(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var m = UninstallExitRegex().Match(output);
        if (!m.Success) return null;
        var text = m.Groups["code"].Value;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : null;
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec) ? dec : null;
    }

    /// <summary>"0x80091007" for 2148077575 (and for its negative 32-bit form); the number itself when it is small. Pure.</summary>
    public static string FormatExitCode(long code)
    {
        if (code is > 0xFFFF and <= uint.MaxValue) return $"0x{code:X8}";
        if (code is < 0 and >= int.MinValue) return $"0x{unchecked((uint)(int)code):X8}";
        return code.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The reason an update whose installed version's uninstaller fails gives (the update's LastError, the failure event and
    /// the tray's card). Says what to do: the agent cannot get past it, and does not retry by itself. Pure.
    /// </summary>
    public static string PreviousUninstallFailedMessage(string displayName, string? installedVersion, long? uninstallerExit, string wingetId)
    {
        var installed = string.IsNullOrWhiteSpace(installedVersion) ? "installed version" : $"installed {installedVersion}";
        var exit = uninstallerExit is { } code ? $" (exit {FormatExitCode(code)})" : string.Empty;
        return $"The uninstaller of the {installed} of {displayName} fails{exit}, and winget runs it before it installs the new version " +
               $"(the package '{wingetId}' replaces the previous version). Repair or uninstall {displayName} by hand, then use its Update button. " +
               "Not retried automatically, and not part of \"Update all\".";
    }

    // ---------------------------------------------------------------- processes holding the installer

    /// <summary>
    /// What an installer logs when it refuses to run while processes use its files and its message box is suppressed. Git for
    /// Windows (Inno Setup) on CPC-hsk-HSNE00X, five times 2026-11-20..25: "Defaulting to Cancel for suppressed message box
    /// (Retry/Cancel): The following process(es) use Git for Windows: grep (PID 22352) cut (PID 26720) tail (PID 14748)
    /// Please terminate those processes and retry." - orphaned Git Bash tools that ran for days, unknown to the catalog.
    /// </summary>
    public const string ProcessesInUseMarker = "The following process(es) use";

    [GeneratedRegex(@"The\s+following\s+process(?:\(es\)|es)?\s+(?:use|are\s+using)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProcessesInUseRegex();

    [GeneratedRegex(@"(?<name>[A-Za-z0-9][A-Za-z0-9 ._+\-]{0,63}?)\s*\(PID\s+(?<pid>\d{1,10})\)", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessWithPidRegex();

    /// <summary>
    /// Process names an installer may name that the agent must never ask a user to close or terminate: the shell, Windows
    /// itself, the installer machinery and the agent. When only such names hold an installer, the failure stays a failure.
    /// </summary>
    public static readonly IReadOnlySet<string> NeverClosed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "csrss", "winlogon", "wininit", "lsass", "services", "smss", "svchost", "System", "Registry", "Idle",
        "sihost", "ctfmon", "fontdrvhost", "taskhostw", "RuntimeBroker", "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost",
        "TextInputHost", "msiexec", "winget", "WindowsPackageManagerServer", "AppInstaller", "AppInstallerCLI", "conhost", "OpenConsole",
        "Arkimentum.AppMonitor.Service", "Arkimentum.AppMonitor.Tray", "Arkimentum.AppMonitor.Admin",
    };

    /// <summary>
    /// The processes an installer named as holding it ("&lt;name&gt; (PID &lt;n&gt;)" after <see cref="ProcessesInUseMarker"/>),
    /// each once, in the order named, without the ones in <see cref="NeverClosed"/>. Empty when the text has no such
    /// message. The list ends at the first line that names no process after the first one that did. Pure.
    /// </summary>
    public static IReadOnlyList<(string Name, int ProcessId)> ParseProcessesInUse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var marker = ProcessesInUseRegex().Matches(text);
        if (marker.Count == 0) return [];
        // The last refusal in the log is the one that ended the install.
        var block = text[(marker[^1].Index + marker[^1].Length)..];
        var lines = block.Split(['\r', '\n'], StringSplitOptions.None);
        var found = new List<(string, int)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var started = false;
        foreach (var raw in lines.Take(200))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.EndsWith(':')) continue;
            var matches = ProcessWithPidRegex().Matches(line);
            if (matches.Count == 0)
            {
                if (started) break;
                continue;
            }
            started = true;
            foreach (Match m in matches)
            {
                var name = Native.ProcessHelper.Normalize(m.Groups["name"].Value.Trim());
                if (name.Length == 0 || NeverClosed.Contains(name)) continue;
                if (!int.TryParse(m.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 4) continue;
                if (seen.Add($"{name}:{pid}")) found.Add((name, pid));
            }
        }
        return found;
    }

    /// <summary>
    /// The reason an install refused for processes in use gives (the update's LastError and the tray's card). Pure.
    /// </summary>
    public static string ProcessesInUseMessage(string displayName, IReadOnlyList<string> names, int installerExit) =>
        $"The installer of {displayName} stopped because {JoinNames(names)} {(names.Count == 1 ? "was" : "were")} running and using its files " +
        $"(installer exit {installerExit}); nothing was installed. Not counted as a failure: they are asked to be closed before the next attempt.";

    /// <summary>"grep", "grep and cut", "grep, cut and tail".</summary>
    public static string JoinNames(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "other processes",
        1 => names[0],
        _ => $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}",
    };

    /// <summary>How much of the end of an installer log is read; the refusal is in its last lines.</summary>
    public const int LogTailBytes = 256 * 1024;

    /// <summary>
    /// The last <paramref name="maxBytes"/> of a log file as text: read shared (the installer may still hold it), the encoding
    /// taken from its byte order mark (Inno writes UTF-8 with BOM; MSI and some others UTF-16), NUL characters dropped. Null
    /// when the file cannot be read. Never throws.
    /// </summary>
    public static string? ReadLogTail(string? path, int maxBytes = LogTailBytes)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bom = new byte[4];
            var bomLength = stream.Read(bom, 0, bom.Length);
            var encoding = DetectEncoding(bom.AsSpan(0, bomLength));
            var start = Math.Max(0, stream.Length - maxBytes);
            // UTF-16 must start on an even byte.
            if (encoding is UnicodeEncoding && start % 2 == 1) start++;
            stream.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[stream.Length - start];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = stream.Read(buffer, read, buffer.Length - read);
                if (n == 0) break;
                read += n;
            }
            var text = encoding.GetString(buffer, 0, read);
            return text.Replace("\0", string.Empty).TrimStart('﻿');
        }
        catch
        {
            return null;
        }
    }

    private static Encoding DetectEncoding(ReadOnlySpan<byte> bom)
    {
        if (bom.Length >= 2 && bom[0] == 0xFF && bom[1] == 0xFE) return Encoding.Unicode;
        if (bom.Length >= 2 && bom[0] == 0xFE && bom[1] == 0xFF) return Encoding.BigEndianUnicode;
        return new UTF8Encoding(false);
    }
}
