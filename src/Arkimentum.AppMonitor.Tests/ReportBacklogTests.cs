using Arkimentum.AppMonitor.Service.Cloud;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>What waits for the next report stays bounded, and commands are carried out once, restarts included.</summary>
public sealed class ReportBacklogTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "appmonitor-backlog-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_folder, true); } catch { } }

    [Fact]
    public void A_backlog_goes_out_in_portions_oldest_first()
    {
        var backlog = new ReportBacklog<int>(perReport: 3, capacity: 10);
        Assert.Equal(0, backlog.Add([1, 2, 3, 4, 5]));
        Assert.Equal([1, 2, 3], backlog.Next());
        Assert.Equal([1, 2, 3], backlog.Next());   // the first report did not get through
        backlog.Sent(3);
        Assert.Equal([4, 5], backlog.Next());
        backlog.Sent(2);
        Assert.Equal(0, backlog.Count);
        Assert.Empty(backlog.Next());
    }

    [Fact]
    public void A_full_backlog_drops_the_oldest()
    {
        var backlog = new ReportBacklog<int>(perReport: 3, capacity: 4);
        Assert.Equal(0, backlog.Add([1, 2, 3, 4]));
        Assert.Equal(2, backlog.Add([5, 6]));
        Assert.Equal([3, 4, 5], backlog.Next());
        Assert.Equal(4, backlog.Count);
        Assert.False(backlog.Contains(1));
        Assert.True(backlog.Contains(6));
    }

    [Fact]
    public void A_command_is_remembered_across_restarts()
    {
        var id = Guid.NewGuid();
        Assert.True(Commands().Add(id));
        Assert.False(Commands().Add(id));
        Assert.True(Commands().Add(Guid.NewGuid()));
    }

    [Fact]
    public void Only_the_newest_commands_are_kept_and_a_damaged_file_starts_a_new_list()
    {
        var commands = Commands();
        var ids = Enumerable.Range(0, ProcessedCommands.Capacity + 2).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids) Assert.True(commands.Add(id));
        Assert.False(commands.Add(ids[2]));
        Assert.True(commands.Add(ids[0]));

        File.WriteAllText(commands.FilePath, "{ not a list");
        Assert.True(Commands().Add(ids[^1]));
        Assert.False(Commands().Add(ids[^1]));
    }

    private ProcessedCommands Commands() => new(NullLogger.Instance, _folder);
}
