using System.Security.Cryptography;
using System.Text;
using Arkimentum.AppMonitor.Install;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

public sealed class RunFolderTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), "AppMonitorTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_parent, recursive: true); } catch { }
    }

    [Fact]
    public async Task A_written_file_can_be_read_but_not_changed_while_it_is_held_and_goes_with_the_folder()
    {
        var folder = RunFolder.Create(_parent);
        using (var held = await folder.WriteFileAsync("script.ps1", "'x'", CancellationToken.None))
        {
            Assert.Equal("'x'", File.ReadAllText(held.Name));
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(held.Name, "'y'"));
            Assert.ThrowsAny<IOException>(() => File.Delete(held.Name));
            await Assert.ThrowsAnyAsync<IOException>(() => folder.WriteFileAsync("script.ps1", "'z'", CancellationToken.None));
        }

        folder.Dispose();
        Assert.False(Directory.Exists(folder.FullPath));
        Assert.True(Directory.Exists(_parent));
    }

    [Fact]
    public async Task A_file_with_other_content_is_not_opened()
    {
        using var folder = RunFolder.Create(_parent);
        var path = Path.Combine(folder.FullPath, "setup.exe");
        File.WriteAllText(path, "other");

        await Assert.ThrowsAsync<IOException>(() => RunFolder.OpenVerifiedAsync(path, SHA256.HashData(Encoding.UTF8.GetBytes("expected")), CancellationToken.None));
        File.Delete(path);   // not left open
    }

    [Fact]
    public void Only_old_entries_of_the_agent_are_removed()
    {
        var oldRun = Directory.CreateDirectory(Path.Combine(_parent, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(oldRun, "setup.exe"), "x");
        var otherFolder = Directory.CreateDirectory(Path.Combine(_parent, "something else")).FullName;
        var oldInstaller = Path.Combine(_parent, "old.exe");
        var oldNote = Path.Combine(_parent, "note.txt");
        File.WriteAllText(oldInstaller, "x");
        File.WriteAllText(oldNote, "x");

        RunFolder.RemoveLeftovers(_parent, e => e.Extension == ".exe");
        Assert.True(Directory.Exists(oldRun) && File.Exists(oldInstaller));   // too young

        RunFolder.RemoveLeftovers(_parent, e => e.Extension == ".exe", DateTime.UtcNow.AddDays(2));
        Assert.False(Directory.Exists(oldRun));
        Assert.False(File.Exists(oldInstaller));
        Assert.True(File.Exists(oldNote));
        Assert.True(Directory.Exists(otherFolder));

        RunFolder.RemoveLeftovers(Path.Combine(_parent, "missing"), _ => true);   // no exception
    }
}
