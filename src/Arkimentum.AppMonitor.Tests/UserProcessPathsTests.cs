using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Service.Policy;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>Which executables named by a per-user install the service asks to be closed, and closes: the user's own only.</summary>
public sealed class UserProcessPathsTests
{
    private const string Anna = @"CONTOSO\anna";
    private const string Grep = @"C:\Users\anna\AppData\Local\Programs\Git\usr\bin\grep.exe";
    private const string Tail = @"C:\Users\anna\AppData\Local\Programs\Git\usr\bin\tail.exe";

    private static BlockingProcessInfo Instance(string? user, bool? elevated) => new() { ProcessName = "grep", ProcessId = 1, SessionId = 1, UserName = user, Elevated = elevated };

    private static IReadOnlyList<string> Own(string? user, params BlockingProcessInfo[] running) => UserProcessPaths.Own([Grep], user, _ => running);

    [Fact]
    public void The_users_own_unelevated_program_counts() => Assert.Equal([Grep], Own(Anna, Instance(@"contoso\ANNA", false), Instance(Anna, false)));

    [Fact]
    public void Nothing_running_another_owner_an_elevated_or_unreadable_instance_does_not()
    {
        Assert.Empty(Own(Anna));
        Assert.Empty(Own(Anna, Instance(@"NT AUTHORITY\SYSTEM", false)));
        Assert.Empty(Own(Anna, Instance(Anna, true)));
        Assert.Empty(Own(Anna, Instance(Anna, null)));
        Assert.Empty(Own(Anna, Instance(null, false)));
        Assert.Empty(Own(Anna, Instance(Anna, false), Instance(Anna, true)));
        Assert.Empty(Own(null, Instance(null, false)));
    }

    [Fact]
    public void Only_full_paths_are_looked_up_each_once()
    {
        var asked = new List<string>();
        var own = UserProcessPaths.Own([null, "", "grep", "grep.exe", @"bin\grep.exe", @"\grep.exe", Grep, " " + Grep.ToUpperInvariant()], Anna,
            p => { asked.Add(p); return [Instance(Anna, false)]; });

        Assert.Equal([Grep], own);
        Assert.Equal([Grep], asked);
        Assert.Empty(UserProcessPaths.Own(null, Anna, _ => [Instance(Anna, false)]));
        Assert.Equal(UserProcessPaths.MaxPaths, UserProcessPaths.Own(Enumerable.Range(0, 99).Select(i => $@"C:\a\{i}.exe"), Anna, _ => [Instance(Anna, false)]).Count);
    }

    [Fact]
    public void Closing_leaves_out_learned_programs_that_are_no_longer_the_users_own()
    {
        var u = new PendingUpdate { AppId = "git", Context = InstallContext.User, ProcessNames = ["git", Grep, Tail], InUseProcessPaths = [Grep, Tail] };

        Assert.Equal(["git", Tail], UserProcessPaths.Closable(u, ["git"], [Tail]));
        Assert.Equal(["git"], UserProcessPaths.Closable(u, ["git"], []));
        Assert.Equal(["git", Grep], UserProcessPaths.Closable(u, ["git", Grep], []));
    }

    [Fact]
    public void A_bare_name_never_joins_the_process_names()
    {
        var u = new PendingUpdate { AppId = "git", Context = InstallContext.System, ProcessNames = ["git"] };

        PolicyEngine.MarkProcessesInUse(u, ["explorer", "tail.exe", Tail], "in use", DateTimeOffset.UtcNow);

        Assert.Equal(["git", Tail], u.ProcessNames);
        Assert.Equal([Tail], u.InUseProcessPaths);
    }
}
