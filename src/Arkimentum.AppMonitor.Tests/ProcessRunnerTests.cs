using System.Diagnostics;
using Arkimentum.AppMonitor.Install;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// The runner waits for the process it started, not for whatever that process leaves behind: a setup that starts the
/// application it installed hands its output pipes on, and "the output ended" then comes hours later or never.
/// </summary>
public class ProcessRunnerTests
{
    private static string Cmd => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

    [Fact]
    public async Task A_child_that_keeps_the_output_open_does_not_delay_or_fail_the_run()
    {
        var sw = Stopwatch.StartNew();
        // The child (ping) inherits stdout and writes a line a second for about 40 seconds; cmd itself ends at once with exit code 7.
        var run = await ProcessRunner.RunAsync(NullLogger.Instance, Cmd, "/d /c \"echo done& start /b ping -n 40 127.0.0.1 & exit 7\"",
            TimeSpan.FromSeconds(60));

        Assert.False(run.TimedOut);
        Assert.Equal(7, run.ExitCode);
        Assert.StartsWith("done", run.StandardOutput);
        // The child keeps writing, so the read goes on up to its limit at most, never to the time-out.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(35), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task A_silent_child_that_keeps_the_output_open_costs_only_a_few_seconds()
    {
        var sw = Stopwatch.StartNew();
        // "timeout"-like silence: powershell sleeps with the inherited pipe open and writes nothing.
        var run = await ProcessRunner.RunAsync(NullLogger.Instance, Cmd, "/d /c \"echo done& start /b powershell.exe -NoProfile -NonInteractive -Command Start-Sleep 25\"",
            TimeSpan.FromSeconds(20));

        Assert.False(run.TimedOut);
        Assert.Equal(0, run.ExitCode);
        Assert.StartsWith("done", run.StandardOutput);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(18), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task All_output_of_a_normal_run_arrives()
    {
        const int lines = 20_000;
        var seen = 0;
        var run = await ProcessRunner.RunAsync(NullLogger.Instance, Cmd, $"/d /c \"for /L %i in (1,1,{lines}) do @echo line %i\"",
            TimeSpan.FromMinutes(2), onOutputLine: _ => Interlocked.Increment(ref seen));

        var received = run.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(lines, received.Length);
        Assert.Equal($"line {lines}", received[^1]);
        Assert.Equal(lines, seen);
    }

    [Fact]
    public async Task A_process_that_runs_too_long_is_terminated()
    {
        var run = await ProcessRunner.RunAsync(NullLogger.Instance, Cmd, "/d /c \"echo started& ping -n 60 127.0.0.1 >nul\"", TimeSpan.FromSeconds(2));

        Assert.True(run.TimedOut);
        Assert.StartsWith("started", run.StandardOutput);
    }

    [Fact]
    public async Task Cancelling_throws()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProcessRunner.RunAsync(NullLogger.Instance, Cmd, "/d /c \"ping -n 60 127.0.0.1 >nul\"", TimeSpan.FromSeconds(60), ct: cts.Token));
    }
}
