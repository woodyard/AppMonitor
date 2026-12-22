using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Arkimentum.AppMonitor.Security;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// The permissions of the data folder, on a temporary folder and as an ordinary user. The test user plays the service; a file
/// "of somebody else" is one others may write to, or - since a test cannot give a file to another account - any file at all
/// under a policy that does not trust the test user.
/// </summary>
public sealed class DataFolderProtectionTests : IDisposable
{
    private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);   // inherited from the temp folder
    private static readonly SecurityIdentifier Everyone = new(WellKnownSidType.WorldSid, null);

    private readonly string _base = Path.Combine(Path.GetTempPath(), "AppMonitorTests", Guid.NewGuid().ToString("N"));
    private readonly string _root;

    public DataFolderProtectionTests()
    {
        _root = Path.Combine(_base, "Arkimentum", "AppMonitor");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_base, recursive: true); } catch { }
    }

    private DataFolderPolicy Policy(bool trustMe = true) => new()
    {
        Root = _root,
        Parent = Path.GetDirectoryName(_root),
        TrustedOwners = trustMe ? [Me, System, Administrators] : [System, Administrators],
        FullControl = [Me, Administrators],
        Readers = [Users],
        Owner = Me,
    };

    private string Put(string relative, string content = "x")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>What an elevated process creates (a build agent) belongs to the Administrators group, which every policy trusts.</summary>
    private static void GiveToMe(string path)
    {
        if (Directory.Exists(path))
        {
            var folder = new DirectorySecurity();
            folder.SetOwner(Me);
            new DirectoryInfo(path).SetAccessControl(folder);
            return;
        }
        var file = new FileSecurity();
        file.SetOwner(Me);
        new FileInfo(path).SetAccessControl(file);
    }

    private static void LetEveryoneWrite(string path)
    {
        if (Directory.Exists(path))
        {
            var info = new DirectoryInfo(path);
            var acl = info.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(Everyone, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories, InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(acl);
            return;
        }
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(Everyone, FileSystemRights.Write, AccessControlType.Allow));
        file.SetAccessControl(security);
    }

    private static string Sddl(string path) => Directory.Exists(path)
        ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access)
        : new FileInfo(path).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    private static List<(string Sid, FileSystemRights Rights)> Rules(string path)
    {
        FileSystemSecurity acl = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        return acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(r => (r.IdentityReference.Value, r.FileSystemRights)).ToList();
    }

    private static bool OthersMayWrite(string path) =>
        Rules(path).Any(r => r.Sid != Me.Value && r.Sid != System.Value && r.Sid != Administrators.Value && (r.Rights & (FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.ChangePermissions)) != 0);

    private static void Mklink(string option, string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink {option} \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private string[] SetAsideNames()
    {
        var folder = Path.Combine(_root, DataFolderProtection.SetAsideFolder);
        return Directory.Exists(folder) ? Directory.GetFileSystemEntries(folder).Select(p => Path.GetFileName(p)!).ToArray() : [];
    }

    [Fact]
    public void Folder_and_parent_are_writable_for_the_service_only_and_a_second_run_changes_nothing()
    {
        Put("state.json", "{}");
        Put(@"Logs\a.log");
        LetEveryoneWrite(_root);   // passed on to Logs by inheritance, as %ProgramData% does

        var first = DataFolderProtection.Apply(Policy());
        DataFolderProtection.Finish(Policy(), first);

        Assert.Empty(first.Warnings);
        foreach (var folder in new[] { _root, Path.GetDirectoryName(_root)!, Path.Combine(_root, "Logs") })
        {
            Assert.False(OthersMayWrite(folder), folder);
            Assert.Contains(Rules(folder), r => r.Sid == Users.Value && r.Rights.HasFlag(FileSystemRights.ReadAndExecute));
        }
        Assert.True(new DirectoryInfo(_root).GetAccessControl().AreAccessRulesProtected);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(_root, "state.json")));
        // New files get the folder's permissions by inheritance.
        Assert.Contains(Rules(Put(@"Logs\new.log")), r => r.Sid == Users.Value);
        Assert.False(OthersMayWrite(Path.Combine(_root, "Logs", "new.log")));

        var before = Sddl(_root);
        var second = DataFolderProtection.Apply(Policy());
        Assert.Empty(second.Changes);
        Assert.Empty(second.Warnings);
        Assert.False(second.HasRemaining);
        Assert.Equal(before, Sddl(_root));
    }

    [Fact]
    public void Missing_folders_are_created()
    {
        Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);
        var report = DataFolderProtection.Apply(Policy());
        Assert.Empty(report.Warnings);
        Assert.True(Directory.Exists(_root));
        Assert.False(OthersMayWrite(_root));
    }

    [Theory]
    [InlineData("cloud-config.json")]
    [InlineData("cloud-config.json.tmp")]
    [InlineData("state.json")]
    [InlineData("update-pending.json")]
    [InlineData(@"Prerequisites\Repair-Winget.ps1")]
    [InlineData(@"Downloads\setup.exe")]
    public void A_file_others_may_write_to_is_moved_aside_and_the_rest_stays(string name)
    {
        var kept = Put("cloud-status.json", "kept");
        var path = Put(name);
        LetEveryoneWrite(path);

        var report = DataFolderProtection.Apply(Policy());

        Assert.False(File.Exists(path));
        Assert.Contains(SetAsideNames(), n => n.EndsWith(Path.GetFileName(name), StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Contains(path, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("kept", File.ReadAllText(kept));
        // Only the service and administrators may look at what was moved.
        Assert.DoesNotContain(Rules(Path.Combine(_root, DataFolderProtection.SetAsideFolder)), r => r.Sid == Users.Value);
        Assert.Empty(DataFolderProtection.Apply(Policy()).Warnings);
    }

    [Fact]
    public void Files_and_folders_of_another_owner_are_moved_aside_whole()
    {
        var files = new[] { Put("cloud-config.json"), Put("device.credential"), Put("x.tmp"), Put(@"Prerequisites\inner\Repair-Winget.ps1") };
        foreach (var path in Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories)) GiveToMe(path);

        DataFolderProtection.Apply(Policy(trustMe: false));

        Assert.All(files, f => Assert.False(File.Exists(f)));
        Assert.Equal(4, SetAsideNames().Length);
        Assert.Contains(SetAsideNames(), n => n.EndsWith("-Prerequisites", StringComparison.Ordinal));
    }

    [Fact]
    public void Update_packages_are_corrected_in_place_because_an_installer_may_be_running_from_there()
    {
        var installer = Put(@"AgentUpdates\1.1.59\Install.ps1");
        Put(@"AgentUpdates\1.1.59\Service\runtimes\a.dll");
        LetEveryoneWrite(Path.Combine(_root, "AgentUpdates"));
        LetEveryoneWrite(installer);

        var report = DataFolderProtection.Apply(Policy());
        Assert.True(report.HasRemaining);   // what is deeper than two levels is left to Finish
        Assert.Empty(DataFolderProtection.Finish(Policy(), report).Warnings);

        Assert.True(File.Exists(installer));
        Assert.Empty(SetAsideNames());
        foreach (var path in Directory.GetFileSystemEntries(Path.Combine(_root, "AgentUpdates"), "*", SearchOption.AllDirectories).Append(Path.Combine(_root, "AgentUpdates")))
            Assert.False(OthersMayWrite(path), path);
        Assert.DoesNotContain(DataFolderProtection.Apply(Policy(trustMe: false)).Warnings, w => w.Contains("AgentUpdates", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(installer));
    }

    [Fact]
    public void Links_are_removed_and_what_they_point_to_is_left_exactly_as_it_was()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_base, "outside")).FullName;
        var file = Path.Combine(outside, "important.txt");
        File.WriteAllText(file, "important");
        LetEveryoneWrite(outside);
        var (folderBefore, fileBefore) = (Sddl(outside), Sddl(file));
        Put(@"AgentUpdates\1.0.0\a.txt");
        LetEveryoneWrite(_root);
        Mklink("/J", Path.Combine(_root, "Downloads"), outside);
        Mklink("/J", Path.Combine(_root, "AgentUpdates", "1.0.1"), outside);
        Mklink("/J", Path.Combine(_root, "AgentUpdates", "1.0.0", "deep"), outside);
        Mklink("/H", Path.Combine(_root, "state.json"), file);

        var report = DataFolderProtection.Apply(Policy());
        var rest = DataFolderProtection.Finish(Policy(), report);

        Assert.Empty(report.Warnings);
        Assert.Empty(rest.Warnings);
        Assert.False(Directory.Exists(Path.Combine(_root, "Downloads")));
        Assert.False(Directory.Exists(Path.Combine(_root, "AgentUpdates", "1.0.1")));
        Assert.False(Directory.Exists(Path.Combine(_root, "AgentUpdates", "1.0.0", "deep")));
        Assert.False(File.Exists(Path.Combine(_root, "state.json")));
        Assert.Equal("important", File.ReadAllText(file));
        Assert.Equal(folderBefore, Sddl(outside));
        Assert.Equal(fileBefore, Sddl(file));
    }

    [Fact]
    public void A_data_folder_that_is_a_link_becomes_a_real_folder()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_base, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "state.json"), "{}");
        var before = Sddl(outside);
        Directory.Delete(_root);
        Mklink("/J", _root, outside);

        var report = DataFolderProtection.Apply(Policy());

        Assert.Empty(report.Warnings);
        Assert.False(new DirectoryInfo(_root).Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        Assert.True(File.Exists(Path.Combine(outside, "state.json")));
        Assert.Equal(before, Sddl(outside));
    }

    [Fact]
    public void The_device_credential_keeps_its_content_and_loses_extra_access()
    {
        var path = Put("device.credential", "secret");
        LetEveryoneWrite(path);

        var report = DataFolderProtection.Apply(Policy());

        Assert.Empty(report.Warnings);
        Assert.Equal("secret", File.ReadAllText(path));
        Assert.Equal(new[] { Me.Value, Administrators.Value }.Order(), Rules(path).Select(r => r.Sid).Order());
        Assert.True(new FileInfo(path).GetAccessControl().AreAccessRulesProtected);
        Assert.Empty(DataFolderProtection.Apply(Policy()).Changes);
    }

    [Fact]
    public void A_file_that_is_held_open_is_reported_and_not_trusted()
    {
        var path = Put("cloud-config.json");
        LetEveryoneWrite(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var report = DataFolderProtection.Apply(Policy());
            Assert.Contains(report.Warnings, w => w.Contains(path, StringComparison.OrdinalIgnoreCase));
            Assert.False(OthersMayWrite(_root));
            Assert.False(DataFolderProtection.IsTrustedFile(Policy(), path));
        }
        DataFolderProtection.Apply(Policy());
        Assert.False(File.Exists(path));
        Assert.True(DataFolderProtection.IsTrustedFile(Policy(), Put("cloud-config.json")));
    }

    [Fact]
    public void A_folder_that_cannot_be_moved_is_corrected_in_place()
    {
        var log = Put(@"Logs\open.log");
        LetEveryoneWrite(Path.Combine(_root, "Logs"));
        using (new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.Read))
            DataFolderProtection.Apply(Policy(trustMe: false));
        Assert.True(Directory.Exists(Path.Combine(_root, "Logs")));
        Assert.False(OthersMayWrite(Path.Combine(_root, "Logs")));
    }

    [Fact]
    public void Nothing_throws_when_the_folder_cannot_be_protected()
    {
        Assert.NotEmpty(DataFolderProtection.Apply(Policy() with { Root = "", Parent = null }).Warnings);
        Assert.NotEmpty(DataFolderProtection.Apply(Policy() with { Root = Path.Combine(_base, "no|such"), Parent = null }).Warnings);
        // A file of our own where the folder should be is left alone.
        var file = Path.Combine(_base, "file");
        File.WriteAllText(file, "x");
        Assert.NotEmpty(DataFolderProtection.Apply(Policy() with { Root = file, Parent = null }).Warnings);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void A_folder_an_administrator_chose_is_only_examined()
    {
        DataFolderProtection.Apply(Policy());
        Assert.False(DataFolderProtection.IsWritableByOthers(Policy()));
        LetEveryoneWrite(_root);
        var before = Sddl(_root);
        Assert.True(DataFolderProtection.IsWritableByOthers(Policy()));
        Assert.Equal(before, Sddl(_root));
    }

    [Fact]
    public void The_service_trusts_system_and_administrators_and_lets_users_read()
    {
        var policy = DataFolderPolicy.ForService(@"C:\ProgramData\Arkimentum\AppMonitor");
        Assert.Equal(@"C:\ProgramData\Arkimentum", policy.Parent);
        Assert.Contains(policy.TrustedOwners, s => s.Value == "S-1-5-18");
        Assert.Contains(policy.TrustedOwners, s => s.Value == "S-1-5-32-544");
        Assert.DoesNotContain(policy.TrustedOwners, s => s == Users || s == Everyone);
        Assert.Equal(new[] { "S-1-5-18", "S-1-5-32-544" }, policy.FullControl.Select(s => s.Value).Order());
        Assert.Equal(new[] { Users }, policy.Readers);
    }

    [Fact]
    public void Atomic_write_replaces_the_file_and_never_touches_a_leftover_temporary_file()
    {
        var path = Put("cloud-config.json", "old");
        var leftover = Put("cloud-config.json.tmp", "leftover");
        AtomicFile.Write(path, "new"u8.ToArray());
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal("leftover", File.ReadAllText(leftover));
        Assert.Equal(2, Directory.GetFiles(_root).Length);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<Exception>(() => AtomicFile.Write(path, "newer"u8.ToArray()));
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }
}
