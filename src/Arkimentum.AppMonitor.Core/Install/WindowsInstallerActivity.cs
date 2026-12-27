using System.Diagnostics;
using System.Management;
using System.Security.AccessControl;

namespace Arkimentum.AppMonitor.Install;

/// <summary>One msiexec.exe process that may hold Windows Installer, for the log (see <see cref="WindowsInstallerActivity.FindInstallers"/>).</summary>
/// <param name="ProcessId">Its pid.</param>
/// <param name="SessionId">Its session (0 for a service-started install).</param>
/// <param name="CommandLine">Its command line, or null when WMI did not give it.</param>
/// <param name="ParentProcessId">The pid of the process that started it.</param>
/// <param name="ParentName">That process's image name, or null when it has exited (or could not be read).</param>
public sealed record WindowsInstallerProcess(int ProcessId, int SessionId, string? CommandLine, int ParentProcessId, string? ParentName)
{
    public string Describe() =>
        $"msiexec.exe pid {ProcessId} (session {SessionId}, started by {ParentName ?? "an exited process"} pid {ParentProcessId}): {CommandLine ?? "command line unknown"}";

    /// <summary>Without the command line, for a message that leaves the device: it may carry properties an administrator would not want in a report.</summary>
    public string DescribeBriefly() =>
        $"msiexec.exe (pid {ProcessId}, session {SessionId}, started by {ParentName ?? "a process that has exited"})";
}

/// <summary>
/// Whether Windows Installer is busy with an installation right now, and who is running it.
/// <para>
/// Windows Installer holds the named mutex <c>Global\_MSIExecute</c> while an installation's transaction runs; Microsoft
/// documents testing for it as the way to tell whether an installation is in progress. A second installation started
/// meanwhile is refused with 1618 (ERROR_INSTALL_ALREADY_RUNNING; winget 0x8A150102). On H-SURFACELAP5 (2026-10-19) five
/// MSI-based updates in a row failed that way within six minutes while something outside AppMonitor installed.
/// </para>
/// <para>
/// The name alone proves nothing: any program, without any rights, can create a mutex of that name and would hold back
/// every update. So it counts only while the Windows Installer service runs (<see cref="IsBusy"/>).
/// </para>
/// </summary>
public static class WindowsInstallerActivity
{
    /// <summary>The mutex Windows Installer holds while an installation runs.</summary>
    public const string ExecuteMutexName = @"Global\_MSIExecute";

    /// <summary>How long the WMI query for the msiexec processes may take.</summary>
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// True while <see cref="ExecuteMutexName"/> exists and the Windows Installer service is there to hold it (see
    /// <see cref="IsBusy"/>). Asked every ten seconds while an update waits, so the processes are listed only when the mutex
    /// exists, and without WMI. Never throws.
    /// </summary>
    public static bool IsInstallInProgress() => MutexExists() && IsBusy(mutexExists: true, InstallerProcesses(), Environment.SystemDirectory);

    /// <summary>
    /// The rule: the mutex counts only when an msiexec.exe of the Windows system folder runs in session 0, where the Windows
    /// Installer service carries out every installation's transaction and where no signed-in user can start a program. What
    /// cannot be read decides for "busy", as before the check: no process list at all (<paramref name="installers"/> null),
    /// or a session 0 msiexec whose image path is unknown (an agent that does not run as SYSTEM). Wrongly "free" does no
    /// harm: an installer that is refused after all (1618) is still handled as busy. Pure.
    /// </summary>
    internal static bool IsBusy(bool mutexExists, IReadOnlyList<(int SessionId, string? ImagePath)>? installers, string systemDirectory)
    {
        if (!mutexExists) return false;
        if (installers is null) return true;
        var image = Path.Combine(systemDirectory, "msiexec.exe");
        return installers.Any(p => p.SessionId == 0
            && (string.IsNullOrWhiteSpace(p.ImagePath) || string.Equals(p.ImagePath, image, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The session and image path of every msiexec.exe, or null when the processes cannot be listed.</summary>
    private static List<(int SessionId, string? ImagePath)>? InstallerProcesses()
    {
        Process[] processes;
        try { processes = Process.GetProcessesByName("msiexec"); }
        catch { return null; }
        var found = new List<(int, string?)>();
        foreach (var p in processes)
        {
            try { found.Add((p.SessionId, Native.ProcessHelper.QueryImagePath(p.Id))); }
            catch { /* it has just exited */ }
            finally { p.Dispose(); }
        }
        return found;
    }

    /// <summary>
    /// Whether <see cref="ExecuteMutexName"/> exists. Only opened for <see cref="MutexRights.Synchronize"/> and disposed
    /// at once: never waited on and never owned, which would block Windows Installer itself. A mutex that exists but may
    /// not be opened (access denied; SYSTEM should never see that) exists. Any other error is "no", so a broken probe can
    /// never keep installs from running.
    /// </summary>
    private static bool MutexExists()
    {
        try
        {
            if (!MutexAcl.TryOpenExisting(ExecuteMutexName, MutexRights.Synchronize, out var mutex)) return false;
            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
        catch { return false; }
    }

    /// <summary>
    /// The failure message for an update that found Windows Installer busy at every attempt for so long that it is reported:
    /// how long, how often, and who holds it as far as <paramref name="installers"/> (<see cref="FindInstallers"/>) tells.
    /// An msiexec started by another msiexec only runs that one's custom actions, so it is named only when nothing else is.
    /// Pure.
    /// </summary>
    public static string DescribeLongBusy(string displayName, TimeSpan busyFor, int attempts, IReadOnlyList<WindowsInstallerProcess> installers)
    {
        var own = installers.Where(p => !string.Equals(p.ParentName, "msiexec.exe", StringComparison.OrdinalIgnoreCase)).ToList();
        var named = own.Count > 0 ? own : installers;
        var holder = named.Count == 0
            ? "The program that is using it could not be identified."
            : $"In use by {string.Join("; ", named.Take(3).Select(p => p.DescribeBriefly()))}.";
        return $"Windows Installer was in use by another installation at each of the last {attempts} attempts, over {(int)busyFor.TotalHours} hours, so {displayName} was not updated. {holder} Restarting the device usually ends a hung installation.";
    }

    /// <summary>
    /// The msiexec.exe processes that are not the Windows Installer service itself (<c>msiexec.exe /V</c>), with what
    /// started them, through WMI's <c>Win32_Process</c>: one of them holds Windows Installer. Throws when WMI fails; the
    /// caller logs and carries on.
    /// </summary>
    public static IReadOnlyList<WindowsInstallerProcess> FindInstallers(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var options = new System.Management.EnumerationOptions { Timeout = QueryTimeout, ReturnImmediately = true, Rewindable = false };
        using var searcher = new ManagementObjectSearcher(new ManagementScope(@"root\cimv2"),
            new ObjectQuery("SELECT ProcessId, SessionId, CommandLine, ParentProcessId FROM Win32_Process WHERE Name = 'msiexec.exe'"), options);
        using var results = searcher.Get();
        var found = new List<WindowsInstallerProcess>();
        foreach (var item in results)
        {
            using (item)
            {
                var commandLine = item["CommandLine"]?.ToString();
                if (IsInstallerService(commandLine)) continue;
                var parent = Convert.ToInt32(item["ParentProcessId"] ?? 0);
                found.Add(new WindowsInstallerProcess(
                    Convert.ToInt32(item["ProcessId"] ?? 0),
                    Convert.ToInt32(item["SessionId"] ?? 0),
                    commandLine,
                    parent,
                    ProcessName(parent)));
            }
        }
        return found;
    }

    /// <summary>
    /// Whether an msiexec command line is the Windows Installer service (<c>C:\Windows\system32\msiexec.exe /V</c>), which
    /// runs whenever anything installs and says nothing about who does. Pure, so the rule is testable.
    /// </summary>
    internal static bool IsInstallerService(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return false;
        var tokens = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Length >= 2
            && tokens.Skip(1).All(t => string.Equals(t, "/V", StringComparison.OrdinalIgnoreCase));
    }

    private static string? ProcessName(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName + ".exe";
        }
        catch { return null; }
    }
}
