using System.Diagnostics;
using System.Security.Principal;
using Arkimentum.AppMonitor.Models;

namespace Arkimentum.AppMonitor.Native;

/// <summary>Process discovery and graceful/forced termination, optionally scoped to one Terminal Services session.</summary>
public static class ProcessHelper
{
    /// <summary>What a <see cref="KillAsync"/> pass actually achieved.</summary>
    /// <param name="Killed">Processes that are gone because we terminated them.</param>
    /// <param name="Survivors">
    /// Processes that are still running; the caller must not pretend the install can proceed. Each carries the
    /// <see cref="BlockingProcessInfo.Reason"/> the kill failed with and, where readable, its executable path.
    /// </param>
    /// <param name="Restarted">
    /// Instances that appeared under a NEW pid while we were killing the old ones - a service, a scheduled task or a
    /// supervisor brought the process straight back. Terminating the old pid succeeded, so without this the caller
    /// would start the install into a process that is still holding the files.
    /// </param>
    public sealed record KillOutcome(
        IReadOnlyList<BlockingProcessInfo> Killed,
        IReadOnlyList<BlockingProcessInfo> Survivors,
        IReadOnlyList<BlockingProcessInfo> Restarted)
    {
        /// <summary>True when everything that was in the way is really gone.</summary>
        public bool Cleared => Survivors.Count == 0 && Restarted.Count == 0;

        /// <summary>Everything that still blocks the install, survivors first.</summary>
        public IReadOnlyList<BlockingProcessInfo> Blocking => [.. Survivors, .. Restarted];
    }

    /// <summary>
    /// Whether a running process counts as blocking an update. <paramref name="sessionId"/> narrows to one user's
    /// session (per-user installs). Null means "every interactive session" - and deliberately not session 0: a
    /// process running there (a scheduled task, a management agent's script, a service's helper) is nothing a user
    /// can save work in or close, and the installer itself copes with files in use the way MSI installers do. The
    /// agent once prompted a user to close a pwsh that ran as SYSTEM in session 0 and then tried to kill it; both
    /// were wrong.
    /// </summary>
    internal static bool IsBlocking(string processName, int processSessionId, HashSet<string> wanted, int? sessionId)
    {
        if (!wanted.Contains(processName)) return false;
        if (sessionId is { } s) return processSessionId == s;
        return processSessionId != 0;
    }

    /// <summary>
    /// Whether a running process counts as blocking: its session is the one asked for, or any interactive one (see the
    /// overload above), and it matches <paramref name="wanted"/> - by name, or for an entry that is a full executable path
    /// (see <see cref="ProcessSelector"/>) by its image path, read only when the name already fits.
    /// </summary>
    internal static bool IsBlocking(Process p, ProcessSelector wanted, int? sessionId)
    {
        var session = p.SessionId;
        if (sessionId is { } s ? session != s : session == 0) return false;
        return wanted.Matches(p.ProcessName, () => QueryImagePath(p.Id)) is not null;
    }

    /// <summary>
    /// Returns the configured entries that match a running process (optionally only in <paramref name="sessionId"/>; see
    /// <see cref="IsBlocking(string, int, HashSet{string}, int?)"/>): a plain name normalized ("pwsh"), a path entry as given
    /// (see <see cref="ProcessSelector"/>), so passing the result on to <see cref="CloseAsync"/> closes exactly those.
    /// </summary>
    public static IReadOnlyList<string> GetRunning(IEnumerable<string> processNames, int? sessionId = null)
    {
        var wanted = new ProcessSelector(processNames);
        if (wanted.IsEmpty) return [];
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var session = p.SessionId;
                if (sessionId is { } s ? session != s : session == 0) continue;
                if (wanted.Matches(p.ProcessName, () => QueryImagePath(p.Id)) is { } entry) found.Add(entry);
            }
            catch { }
            finally { p.Dispose(); }
        }
        return wanted.Entries.Where(found.Contains).ToList();
    }

    /// <summary>
    /// Like <see cref="GetRunning"/>, but one entry per running instance with pid, session, owner and elevation.
    /// The owner and the elevation flag are only readable when the caller may open the process token - SYSTEM can
    /// read every process, a medium-integrity tray agent cannot read an elevated one - so both are optional.
    /// </summary>
    public static IReadOnlyList<BlockingProcessInfo> GetRunningDetails(IEnumerable<string> processNames, int? sessionId = null) =>
        GetRunningDetails(new ProcessSelector(processNames), sessionId);

    private static IReadOnlyList<BlockingProcessInfo> GetRunningDetails(ProcessSelector wanted, int? sessionId)
    {
        if (wanted.IsEmpty) return [];
        var result = new List<BlockingProcessInfo>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (!IsBlocking(p, wanted, sessionId)) continue;
                result.Add(Inspect(p));
            }
            catch { }
            finally { p.Dispose(); }
        }
        return result.OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.ProcessId).ToList();
    }

    /// <summary>
    /// Asks the processes to close (WM_CLOSE to the main window), waits, then kills what is left when <paramref name="force"/>.
    /// Returns the names that are still running afterwards.
    /// </summary>
    public static async Task<IReadOnlyList<string>> CloseAsync(IEnumerable<string> processNames, int? sessionId, TimeSpan gracefulWait, bool force, CancellationToken ct)
    {
        var targets = Collect(new ProcessSelector(processNames), sessionId);

        try
        {
            foreach (var p in targets)
            {
                try { p.CloseMainWindow(); } catch { }
            }

            var deadline = DateTime.UtcNow + gracefulWait;
            while (DateTime.UtcNow < deadline && targets.Any(IsRunning))
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }

            if (force)
            {
                foreach (var p in targets.Where(IsRunning))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            return targets.Where(IsRunning).Select(p => p.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        finally
        {
            foreach (var p in targets) p.Dispose();
        }
    }

    /// <summary>
    /// Terminates the matching processes outright (no WM_CLOSE: console processes and processes in other sessions
    /// have no window to close), waits <paramref name="settleWait"/> for the kernel to catch up, then reports what
    /// died and what survived. Only ever called from the service, which runs as SYSTEM and can therefore reach
    /// elevated processes and other users' sessions.
    /// </summary>
    public static async Task<KillOutcome> KillAsync(IEnumerable<string> processNames, int? sessionId, TimeSpan settleWait, CancellationToken ct)
    {
        var wanted = new ProcessSelector(processNames);
        var killed = new List<BlockingProcessInfo>();
        var survivors = new List<BlockingProcessInfo>();
        var restarted = new List<BlockingProcessInfo>();
        if (wanted.IsEmpty) return new KillOutcome(killed, survivors, restarted);

        var targets = Collect(wanted, sessionId);
        // Every pid we saw before the kill; anything outside this set afterwards is a NEW instance, not a survivor.
        var seenPids = new HashSet<int>();
        try
        {
            var attempted = new List<(Process Process, BlockingProcessInfo Info)>();
            foreach (var p in targets)
            {
                var info = Inspect(p);
                seenPids.Add(info.ProcessId);
                try
                {
                    p.Kill(entireProcessTree: true);
                    attempted.Add((p, info));
                }
                catch (InvalidOperationException) { killed.Add(info); } // exited between enumeration and the kill
                catch (Exception ex)
                {
                    // Why SYSTEM could not end it is the whole point of the log line: a protected process, a token
                    // the kernel refuses, an access-denied from a driver. Without the code nobody can act on it.
                    info.Reason = BlockingProcessInfo.DescribeFailure(ex);
                    info.ExecutablePath ??= SafeExecutablePath(p);
                    survivors.Add(info);
                }
            }

            if (attempted.Count > 0 && settleWait > TimeSpan.Zero)
                await Task.Delay(settleWait, ct).ConfigureAwait(false);

            foreach (var (process, info) in attempted)
            {
                if (IsRunning(process))
                {
                    info.Reason ??= "still running after it was terminated";
                    info.ExecutablePath ??= SafeExecutablePath(process);
                    survivors.Add(info);
                }
                else killed.Add(info);
            }
        }
        finally
        {
            foreach (var p in targets) p.Dispose();
        }

        // A process a supervisor restarts comes back under a new pid, and the old pid really is gone - so the kill
        // "succeeded" while the files are still held. Look again in the same scope and say so instead.
        foreach (var info in GetRunningDetails(wanted, sessionId))
        {
            if (seenPids.Contains(info.ProcessId)) continue;
            if (survivors.Any(s => s.ProcessId == info.ProcessId)) continue;
            info.Reason = BlockingProcessInfo.RestartedReason(info.ProcessId);
            info.ExecutablePath ??= SafeExecutablePath(info.ProcessId);
            restarted.Add(info);
        }

        return new KillOutcome(killed, survivors, restarted);
    }

    /// <summary>
    /// One line naming everything that still blocks <paramref name="displayName"/> after a forced close, for the log,
    /// the reported event and the install failure the user sees. Pure, so the wording is testable.
    /// </summary>
    public static string DescribeFailure(KillOutcome outcome, string displayName)
    {
        var parts = new List<string>(2);
        if (outcome.Survivors.Count > 0) parts.Add($"Could not close {BlockingProcessInfo.Describe(outcome.Survivors)}");
        if (outcome.Restarted.Count > 0) parts.Add($"{BlockingProcessInfo.Describe(outcome.Restarted)} started again");
        return parts.Count == 0
            ? $"{displayName} was not updated."
            : $"{string.Join("; ", parts)}; {displayName} was not updated.";
    }

    /// <summary>Opens every live process whose name matches, optionally narrowed to one session. The caller disposes them.</summary>
    private static List<Process> Collect(ProcessSelector wanted, int? sessionId)
    {
        var targets = new List<Process>();
        if (wanted.IsEmpty) return targets;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (IsBlocking(p, wanted, sessionId)) targets.Add(p);
                else p.Dispose();
            }
            catch { p.Dispose(); }
        }
        return targets;
    }

    /// <summary>Reads what we are allowed to read about a process; anything the token refuses stays null.</summary>
    private static BlockingProcessInfo Inspect(Process p)
    {
        var info = new BlockingProcessInfo { ProcessName = p.ProcessName, ProcessId = p.Id, SessionId = -1 };
        try { info.SessionId = p.SessionId; } catch { }
        try
        {
            if (NativeMethods.OpenProcessToken(p.Handle, NativeMethods.TOKEN_QUERY, out var token))
            {
                using (token)
                using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                {
                    info.UserName = identity.Name;
                    // A filtered (non-elevated) administrator token carries the Administrators group as deny-only,
                    // so this is elevation rather than plain group membership.
                    info.Elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
        }
        catch { /* not readable from this context - leave UserName/Elevated unset */ }
        return info;
    }

    private static bool IsRunning(Process p)
    {
        try { p.Refresh(); return !p.HasExited; } catch { return false; }
    }

    /// <summary>
    /// The executable behind a process, or null when it cannot be read (an exited process, a protected one, or a
    /// bitness mismatch). Never throws: it exists purely so a log line can say which pwsh this actually was.
    /// </summary>
    private static string? SafeExecutablePath(Process p)
    {
        try { return p.MainModule?.FileName; } catch { return null; }
    }

    private static string? SafeExecutablePath(int processId)
    {
        try
        {
            using var p = Process.GetProcessById(processId);
            return SafeExecutablePath(p);
        }
        catch { return null; }
    }

    /// <summary>
    /// Whether a process runs from the install folder of one of the MSIX packages named by
    /// <paramref name="packageFullNames"/> (<c>…\WindowsApps\&lt;package full name&gt;\…</c>), in <paramref name="sessionId"/>
    /// or, when that is null, in any interactive session (see <see cref="IsBlocking"/>). Reads only each process's image
    /// path, with the limited query right a user has for its own processes; a process it may not read is skipped. Never
    /// throws: a failure is "no".
    /// </summary>
    public static bool AnyRunningFromPackage(IReadOnlyCollection<string> packageFullNames, int? sessionId)
    {
        if (packageFullNames.Count == 0) return false;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    var session = p.SessionId;
                    if (sessionId is { } s ? session != s : session == 0) continue;
                    if (IsInPackageFolder(QueryImagePath(p.Id), packageFullNames)) return true;
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="imagePath"/> lies in the folder of one of the packages: a <c>WindowsApps</c> folder whose
    /// subfolder is the package full name (<c>Microsoft.WindowsTerminal_1.24.11911.0_x64__8wekyb3d8bbwe</c>). Pure, so the
    /// rule is testable. The whole folder name must match, so another version or another package with a longer name
    /// (Microsoft.WindowsTerminalPreview) never does.
    /// </summary>
    internal static bool IsInPackageFolder(string? imagePath, IEnumerable<string> packageFullNames)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return false;
        foreach (var fullName in packageFullNames)
        {
            if (string.IsNullOrWhiteSpace(fullName)) continue;
            if (imagePath.Contains($@"\WindowsApps\{fullName.Trim()}\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// The image path and session of a live process whose name is <paramref name="expectedName"/> (so a pid reused by
    /// another program does not count), or null when it is gone, is another program or cannot be read. Never throws.
    /// </summary>
    public static (string ImagePath, int SessionId)? ImageOf(int processId, string expectedName)
    {
        try
        {
            using var p = Process.GetProcessById(processId);
            if (!string.Equals(p.ProcessName, Normalize(expectedName), StringComparison.OrdinalIgnoreCase)) return null;
            var path = QueryImagePath(processId);
            return string.IsNullOrWhiteSpace(path) ? null : (path, p.SessionId);
        }
        catch { return null; }
    }

    /// <summary>The full image path of a process, or null when it cannot be read.</summary>
    internal static string? QueryImagePath(int processId)
    {
        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            var size = buffer.Length;
            return NativeMethods.QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
        }
        finally { NativeMethods.CloseHandle(handle); }
    }

    public static string Normalize(string name)
    {
        var n = name.Trim();
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }
}
