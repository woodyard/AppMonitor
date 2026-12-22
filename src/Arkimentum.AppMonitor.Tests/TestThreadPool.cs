using System.Runtime.CompilerServices;

namespace Arkimentum.AppMonitor.Tests;

internal static class TestThreadPool
{
    /// <summary>
    /// The pool starts with one thread per processor and adds more slowly. On a build agent with few processors, tests that block
    /// a thread for a moment then hold up the timers and continuations of the others, and tests with a time limit fail.
    /// </summary>
    [ModuleInitializer]
    internal static void Widen() => ThreadPool.SetMinThreads(64, 64);
}
