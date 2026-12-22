using System.Diagnostics;
using System.Text;
using Arkimentum.AppMonitor.Models;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Install;

/// <summary>Outcome of a child process started by <see cref="ProcessRunner"/>.</summary>
/// <param name="ExitCode">The process exit code, or -1 when it could not be started / was killed.</param>
/// <param name="StandardOutput">Captured stdout (UTF-8).</param>
/// <param name="StandardError">Captured stderr (UTF-8).</param>
/// <param name="TimedOut">True when the process exceeded the timeout and was killed.</param>
/// <param name="StartFailure">Set when the process could not be started at all.</param>
public sealed record ProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false,
    string? StartFailure = null)
{
    public bool Started => StartFailure is null;

    /// <summary>stdout and stderr merged, in that order.</summary>
    public string CombinedOutput =>
        string.IsNullOrWhiteSpace(StandardError) ? StandardOutput
        : string.IsNullOrWhiteSpace(StandardOutput) ? StandardError
        : StandardOutput + Environment.NewLine + StandardError;

    /// <summary>The last <paramref name="count"/> non-empty output lines, for error messages.</summary>
    public string LastLines(int count = 4)
    {
        var lines = CombinedOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0)
            .ToList();
        if (lines.Count == 0) return string.Empty;
        return string.Join(" | ", lines.Skip(Math.Max(0, lines.Count - count)));
    }
}

/// <summary>
/// Starts console processes without ever showing a window or prompting, captures stdout/stderr as UTF-8, and kills the
/// whole process tree on timeout or cancellation. Safe to use from LocalSystem.
/// </summary>
public static class ProcessRunner
{
    /// <summary>
    /// Extra environment variables for every child process the agent starts in the given context, or null for none.
    /// In a user's session (the tray agent) this sets <c>__COMPAT_LAYER=RunAsInvoker</c>: Windows then does not raise a
    /// UAC prompt for an executable whose manifest requests administrator rights or that installer detection flags as a
    /// setup program; it runs with the user's own rights and either succeeds per user or fails, and that failure is
    /// reported. The variable is inherited by grandchildren, so it also covers the installers winget starts. It does
    /// NOT stop a process that explicitly asks for elevation (ShellExecute with the "runas" verb), which is why the
    /// winget provider never starts a machine-wide installer in the user context in the first place; this is the
    /// second line of defence. Null for LocalSystem: the service is already elevated and must not change how
    /// installers behave there.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? ChildEnvironment(ExecutionContextInfo context) =>
        context.IsSystem ? null : UserContextEnvironment;

    private static readonly IReadOnlyDictionary<string, string> UserContextEnvironment =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["__COMPAT_LAYER"] = "RunAsInvoker" };

    /// <summary>
    /// Runs <paramref name="fileName"/> with <paramref name="arguments"/> and waits for it to exit. Only the process itself is
    /// waited for: a child it leaves behind (a setup that starts the application it installed) inherits its output pipes and
    /// may hold them open for hours, so the output is read to its end only as far as <see cref="DrainAsync"/> allows.
    /// </summary>
    /// <param name="logger">Logger; the exact command line is logged at Debug level.</param>
    /// <param name="fileName">Executable path.</param>
    /// <param name="arguments">Command line arguments (already quoted).</param>
    /// <param name="timeout">Maximum run time; the process tree is killed when it elapses.</param>
    /// <param name="onOutputLine">Optional per-line callback for progress reporting.</param>
    /// <param name="workingDirectory">Optional working directory. Must not be a user profile path under LocalSystem.</param>
    /// <param name="environment">Optional extra environment variables.</param>
    /// <param name="ct">Cancellation token; cancelling kills the process tree.</param>
    public static async Task<ProcessRunResult> RunAsync(
        ILogger logger,
        string fileName,
        string arguments,
        TimeSpan timeout,
        Action<string>? onOutputLine = null,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            psi.WorkingDirectory = workingDirectory;
        if (environment is not null)
        {
            foreach (var (k, v) in environment) psi.Environment[k] = v;
        }

        logger.LogDebug("Running: \"{FileName}\" {Arguments} (timeout {Timeout})", fileName, arguments, timeout);

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Not WaitForExitAsync: with redirected output that also waits for the end of the output.
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult();
        // A child that outlives the process can still write while the result is built: the builders are read under the
        // lock, and nothing is taken in once the output has been closed.
        var gate = new object();
        var closed = false;
        var lastOutput = Stopwatch.GetTimestamp();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) { stdoutDone.TrySetResult(); return; }
            lock (gate)
            {
                if (closed) return;
                stdout.Append(e.Data).Append('\n');
            }
            Volatile.Write(ref lastOutput, Stopwatch.GetTimestamp());
            if (onOutputLine is not null) { try { onOutputLine(e.Data); } catch { } }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) { stderrDone.TrySetResult(); return; }
            lock (gate)
            {
                if (closed) return;
                stderr.Append(e.Data).Append('\n');
            }
            Volatile.Write(ref lastOutput, Stopwatch.GetTimestamp());
        };

        try
        {
            if (!process.Start())
                return new ProcessRunResult(-1, string.Empty, string.Empty, StartFailure: $"Failed to start '{fileName}'.");
            // Which session the child landed in is the one fact that decides whether it can ever show a prompt to a
            // user: a service's children belong in session 0. Logged at Information because it was exactly what was
            // missing when a device showed UAC prompts for installs the SYSTEM service had started.
            try { logger.LogInformation("Started \"{FileName}\" as pid {Pid} in session {Session}", Path.GetFileName(fileName), process.Id, process.SessionId); }
            catch { /* the child may already be gone */ }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to start \"{FileName}\" {Arguments}", fileName, arguments);
            return new ProcessRunResult(-1, string.Empty, string.Empty, StartFailure: $"Failed to start '{fileName}': {ex.Message}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try { process.StandardInput.Close(); } catch { }   // never let an installer block on stdin

        var timedOut = false;
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            await exited.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && HasExited(process))
        {
            // It ended just as the time ran out: its own exit code counts, and there is nothing to kill.
        }
        catch (OperationCanceledException)
        {
            timedOut = timeoutCts.IsCancellationRequested;
            logger.LogWarning("{Reason} after {Timeout}; killing process tree of \"{FileName}\" (pid {Pid}).",
                timedOut ? "Timed out" : "Cancelled", timeout, fileName, SafePid(process));
            Kill(process);
            try { await exited.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false); } catch { }
            if (!timedOut) ct.ThrowIfCancellationRequested();
        }

        if (!await DrainAsync(Task.WhenAll(stdoutDone.Task, stderrDone.Task), () => Volatile.Read(ref lastOutput)).ConfigureAwait(false))
        {
            logger.LogDebug("\"{FileName}\" (pid {Pid}) has exited, but something it started still holds its output; not waiting for that.", fileName, SafePid(process));
            try { process.CancelOutputRead(); } catch { }
            try { process.CancelErrorRead(); } catch { }
        }

        var exitCode = -1;
        try { exitCode = process.ExitCode; } catch { }

        string output, error;
        lock (gate)
        {
            closed = true;
            output = stdout.ToString();
            error = stderr.ToString();
        }
        var result = new ProcessRunResult(exitCode, output, error, timedOut);
        logger.LogDebug("\"{FileName}\" exited with {ExitCode} (0x{Hex}){Timeout}. Output:\n{Output}",
            fileName, exitCode, exitCode.ToString("X8"), timedOut ? " [TIMED OUT]" : string.Empty, Truncate(result.CombinedOutput, 8000));
        return result;
    }

    /// <summary>How long the output may stay silent after the process has exited before the pipes are given up on.</summary>
    private static readonly TimeSpan DrainIdle = TimeSpan.FromSeconds(5);

    /// <summary>The longest the output is read after the process has exited, however much still arrives.</summary>
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Lets the output readers finish once the process has exited. They end by themselves when the pipes close, which is
    /// at once unless a child inherited them; as long as output still arrives it is read on, so a slow reader loses
    /// nothing. Returns false when the pipes are still open after <see cref="DrainIdle"/> without output (or after
    /// <see cref="DrainLimit"/> in any case).
    /// </summary>
    private static async Task<bool> DrainAsync(Task done, Func<long> lastOutput)
    {
        var started = Stopwatch.GetTimestamp();
        while (!done.IsCompleted)
        {
            var idle = DrainIdle - Stopwatch.GetElapsedTime(Math.Max(started, lastOutput()));
            var left = DrainLimit - Stopwatch.GetElapsedTime(started);
            var wait = idle < left ? idle : left;
            if (wait <= TimeSpan.Zero) return false;
            try { await done.WaitAsync(wait, CancellationToken.None).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        return true;
    }

    private static bool HasExited(Process p) { try { return p.HasExited; } catch { return false; } }

    private static int SafePid(Process p) { try { return p.Id; } catch { return -1; } }

    private static void Kill(Process p)
    {
        try { p.Kill(entireProcessTree: true); }
        catch { try { p.Kill(); } catch { } }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + $"... [{s.Length - max} more characters]";
}
