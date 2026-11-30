using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Native;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Providers;

/// <summary>
/// Failures of a winget upgrade that say more than "the installer failed": the installer refused to run while processes
/// used its files (named in its log), or the installed version's uninstaller failed (see <see cref="InstallFailureClassifier"/>).
/// The network case is recognised from the exit code alone, in <see cref="InterpretWingetExitCode"/>.
/// </summary>
public sealed partial class WingetProvider
{
    /// <summary>
    /// A failed upgrade's result, classified: the reason of an uninstaller failure rewritten to say what to do, or the
    /// processes the installer named as holding it (from winget's output and the end of <paramref name="logPath"/>) added as
    /// <see cref="InstallResult.ProcessesInUse"/>. Anything else is returned unchanged.
    /// </summary>
    private InstallResult ClassifyInstallerRefusal(AppPolicy app, PendingUpdate update, string wingetId, InstallResult result, ProcessRunResult run, string? logPath)
    {
        if (result.Success || result.InstallerBusy || result.NetworkUnavailable) return result;
        var name = string.IsNullOrWhiteSpace(update.DisplayName) ? (string.IsNullOrWhiteSpace(app.DisplayName) ? app.AppId : app.DisplayName) : update.DisplayName;
        if (result.PreviousUninstallFailed)
            return WithPreviousUninstallReason(result, name, update.InstalledVersion, wingetId, run.CombinedOutput);

        var text = run.CombinedOutput + Environment.NewLine + (InstallFailureClassifier.ReadLogTail(logPath) ?? string.Empty);
        var classified = WithProcessesInUse(result, name, text, ProcessHelper.ImageOf);
        if (classified.ProcessesInUse is { Count: > 0 } names)
            _logger.LogWarning("{AppId}: the installer refused to run while {Processes} used its files; still running in a user session: {Paths}.",
                app.AppId, string.Join(", ", names), classified.ProcessesInUsePaths is { Count: > 0 } paths ? string.Join(", ", paths) : "none");
        return classified;
    }

    /// <summary>The failure of an upgrade whose installed version's uninstaller failed, with a reason that says what to do. Pure.</summary>
    internal static InstallResult WithPreviousUninstallReason(InstallResult result, string displayName, string? installedVersion, string wingetId, string? output) =>
        result with
        {
            PreviousUninstallFailed = true,
            Message = InstallFailureClassifier.PreviousUninstallFailedMessage(displayName, installedVersion, InstallFailureClassifier.UninstallerExitCode(output), wingetId)
                      + $" (winget exit 0x{result.ExitCode:X8})",
        };

    /// <summary>
    /// The failure with <see cref="InstallResult.ProcessesInUse"/> when <paramref name="text"/> (winget's output and the
    /// installer log) names processes that held the installer, and their executables that still run outside session 0 as
    /// <see cref="InstallResult.ProcessesInUsePaths"/> (<paramref name="imageOf"/>: pid and name to image path and session).
    /// Unchanged when nothing is named. Pure apart from the delegate.
    /// </summary>
    internal static InstallResult WithProcessesInUse(InstallResult result, string displayName, string? text,
        Func<int, string, (string ImagePath, int SessionId)?> imageOf)
    {
        if (result.Success) return result;
        var holders = InstallFailureClassifier.ParseProcessesInUse(text);
        if (holders.Count == 0) return result;
        var names = holders.Select(h => h.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var paths = new List<string>();
        foreach (var (name, pid) in holders)
        {
            // Session 0 is never anyone's to close (the blocking-processes rule); a process that is gone needs nothing.
            if (imageOf(pid, name) is not { } image || image.SessionId == 0) continue;
            if (!paths.Contains(image.ImagePath, StringComparer.OrdinalIgnoreCase)) paths.Add(image.ImagePath);
        }
        var installerExit = InstallerExitCode(text) ?? result.ExitCode;
        return result with
        {
            ProcessesInUse = names,
            ProcessesInUsePaths = paths,
            Message = InstallFailureClassifier.ProcessesInUseMessage(displayName, names, installerExit),
        };
    }

    private static int? InstallerExitCode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(text, @"Installer failed with exit code:\s*(-?\d+)\b");
        return m.Success && int.TryParse(m.Groups[1].Value, out var code) ? code : null;
    }
}
