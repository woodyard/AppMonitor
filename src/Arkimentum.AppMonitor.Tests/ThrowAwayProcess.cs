using System.Diagnostics;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// A real process for the tests that close or kill something: a copy of cmd.exe under a name no other program has, so
/// nothing else on the machine can ever match. It waits for input that never comes and ends by itself when the test host
/// does, since its input closes then.
/// </summary>
internal sealed class ThrowAwayProcess : IDisposable
{
    private readonly Process _process;

    private ThrowAwayProcess(string path)
    {
        Path = path;
        _process = Process.Start(new ProcessStartInfo(path, "/d /q") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true })!;
    }

    /// <summary>The session of this test run, passed explicitly: a build agent may run in session 0, which "every session" leaves out.</summary>
    public static int Session { get; } = Process.GetCurrentProcess().SessionId;

    public static string UniqueName() => "appmon-test-" + Guid.NewGuid().ToString("N")[..12];

    public string Path { get; }
    public int Id => _process.Id;
    public bool IsRunning => !_process.HasExited;

    /// <summary>Starts <c>&lt;folder&gt;\&lt;name&gt;.exe</c>, copied there first when it is not yet.</summary>
    public static ThrowAwayProcess Start(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, name + ".exe");
        if (!File.Exists(path)) File.Copy(System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe"), path);
        return new ThrowAwayProcess(path);
    }

    public void Dispose()
    {
        try { _process.Kill(); _process.WaitForExit(10_000); } catch { }
        _process.Dispose();
    }

    /// <summary>A temporary folder that is removed again; an executable that only just ended may stay locked for a moment.</summary>
    public sealed class Folder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("appmon-proc-").FullName;

        public void Dispose()
        {
            for (var i = 0; i < 20; i++)
            {
                try { Directory.Delete(Path, recursive: true); return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
            }
        }
    }
}
