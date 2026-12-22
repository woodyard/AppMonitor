using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Arkimentum.AppMonitor.Models;
using Microsoft.Win32.SafeHandles;

namespace Arkimentum.AppMonitor.Security;

/// <summary>Which folder is protected and for whom. <see cref="ForService"/> is what the agent uses; tests use their own accounts.</summary>
public sealed record DataFolderPolicy
{
    /// <summary>The data folder (<c>%ProgramData%\Arkimentum\AppMonitor</c>).</summary>
    public required string Root { get; init; }
    /// <summary>The folder above it, protected as well (its other content is left alone); null = not touched.</summary>
    public string? Parent { get; init; }
    /// <summary>Accounts whose files the service trusts, and which may have write access to them. An ordinary user can never make one of these the owner of a file.</summary>
    public required IReadOnlyList<SecurityIdentifier> TrustedOwners { get; init; }
    /// <summary>Accounts with full control.</summary>
    public required IReadOnlyList<SecurityIdentifier> FullControl { get; init; }
    /// <summary>Accounts that may read (the unelevated admin console shows cloud-status.json, a user may read the logs).</summary>
    public IReadOnlyList<SecurityIdentifier> Readers { get; init; } = [];
    /// <summary>The owner given to what is taken over.</summary>
    public required SecurityIdentifier Owner { get; init; }

    public static DataFolderPolicy ForService(string root)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var trustedInstaller = new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
        return new DataFolderPolicy
        {
            Root = root,
            Parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root)),
            TrustedOwners = [administrators, system, trustedInstaller],
            FullControl = [system, administrators],
            Readers = [new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)],
            Owner = administrators,
        };
    }
}

/// <summary>What <see cref="DataFolderProtection"/> did. It runs before the log exists, so the caller writes this to it later.</summary>
public sealed class DataFolderReport
{
    public List<string> Changes { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>Folders deep in the tree whose content still has to be brought in line (<see cref="DataFolderProtection.Finish"/>).</summary>
    internal List<(string Path, int Depth)> Remaining { get; } = [];
    public bool HasRemaining => Remaining.Count > 0;
}

/// <summary>
/// Keeps the agent's data folder writable for the service and administrators only, and readable for users: it holds the
/// organization configuration, the service's state and downloaded packages.
///
/// <para>
/// The permissions come first, then what was there already. Content is kept when it has a trusted owner and nobody else has
/// write access. Anything else is not simply given a new owner, because its content would still be somebody else's; it is
/// moved to the <see cref="SetAsideFolder"/> folder (readable for administrators only) and the service starts without it.
/// That is affordable: the configuration is downloaded again and the device enrolls again with its enrollment key, and only
/// a lost state file costs deferrals and deadlines. Files that administrators created are owned by the Administrators group in any default Windows installation, so this does not touch them; under the policy
/// "default owner: object creator" a personal account owns them, and whether that account is an administrator cannot be
/// established reliably for Entra ID accounts, so those are moved aside too, where they can be restored from.
/// </para>
/// <para>
/// Everything is judged and changed through a handle to the entry itself. Links (junctions, symbolic links, additional
/// hard links) are removed as links; what they point to is never opened, changed or deleted, and permissions are set per
/// entry instead of letting Windows propagate them down the tree. Nothing here throws: the service must start regardless.
/// </para>
/// </summary>
public sealed partial class DataFolderProtection
{
    /// <summary>Where distrusted files and folders are moved. Administrators only.</summary>
    public const string SetAsideFolder = "SetAside";
    /// <summary>
    /// Update packages. Not judged by content (every update is downloaded and verified into a new folder), and never moved: an
    /// installer that is replacing the agent runs from here. Its permissions are corrected in place.
    /// </summary>
    private const string PackagesFolder = "AgentUpdates";
    private const string CredentialFile = "device.credential";
    /// <summary>Entries down to this level are always looked at; deeper ones only while their folder's permissions had to be corrected.</summary>
    private const int AlwaysInspectedDepth = 2;

    private readonly DataFolderPolicy _policy;
    private readonly string _root;
    private readonly HashSet<SecurityIdentifier> _trusted;
    private readonly byte[] _folderSecurity, _childFolderSecurity, _childFileSecurity, _secretFileSecurity, _setAsideSecurity;
    private readonly DataFolderReport _report = new();

    private DataFolderProtection(DataFolderPolicy policy)
    {
        _policy = policy;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(policy.Root));
        _trusted = [.. policy.TrustedOwners];
        _folderSecurity = Descriptor("P", "OICI", policy.Readers);
        _childFolderSecurity = Descriptor("ARAI", "OICIID", policy.Readers);
        _childFileSecurity = Descriptor("ARAI", "ID", policy.Readers);
        _secretFileSecurity = Descriptor("P", "", []);
        _setAsideSecurity = Descriptor("P", "OICI", []);
    }

    /// <summary>
    /// Protects the folder (creating it when missing) and deals with what is in it. Quick: the first two levels are always
    /// inspected, what lies deeper is left for <see cref="Finish"/> and only when permissions had to be corrected. Never throws.
    /// </summary>
    public static DataFolderReport Apply(DataFolderPolicy policy)
    {
        DataFolderProtection protection;
        try { protection = new DataFolderProtection(policy); }
        catch (Exception ex)
        {
            var failed = new DataFolderReport();
            failed.Warnings.Add($"The permissions of {policy.Root} could not be checked: {ex.Message}");
            return failed;
        }
        protection.Guarded(policy.Root, protection.Run);
        return protection._report;
    }

    /// <summary>The rest of <see cref="Apply"/>: folders further down that still have their old permissions. Can run in the background. Never throws.</summary>
    public static DataFolderReport Finish(DataFolderPolicy policy, DataFolderReport applied)
    {
        if (applied.Remaining.Count == 0) return new DataFolderReport();
        var protection = new DataFolderProtection(policy);
        protection.Guarded(policy.Root, () =>
        {
            using var privileges = TokenPrivileges.Enable();
            var queue = new Queue<(string Path, int Depth)>(applied.Remaining);
            applied.Remaining.Clear();
            while (queue.TryDequeue(out var next))
            {
                protection.Guarded(next.Path, () => protection.InspectChildren(next.Path, next.Depth));
                foreach (var deeper in protection._report.Remaining) queue.Enqueue(deeper);
                protection._report.Remaining.Clear();
            }
        });
        return protection._report;
    }

    /// <summary>
    /// For a folder an administrator has chosen (StateDirectory): whether accounts other than the trusted ones may write to
    /// it. Its permissions are the administrator's and are not changed. False when it cannot be told.
    /// </summary>
    public static bool IsWritableByOthers(DataFolderPolicy policy)
    {
        try
        {
            var protection = new DataFolderProtection(policy);
            using var entry = Entry.Open(protection._root);
            return !protection.IsTrusted(entry);
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Whether this file has a trusted owner and no write access for others, for a file that matters enough to ask again when
    /// it is read.
    /// </summary>
    public static bool IsTrustedFile(DataFolderPolicy policy, string path)
    {
        try
        {
            using var entry = Entry.Open(path);
            return !entry.IsLink && !entry.IsDirectory && new DataFolderProtection(policy).IsTrusted(entry);
        }
        catch (Exception) { return false; }
    }

    private void Run()
    {
        using var privileges = TokenPrivileges.Enable();
        // Each on its own: a parent that cannot be changed is no reason to leave the folder itself as it is.
        if (_policy.Parent is { } parent) Guarded(parent, () => SecureFolder(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent))));
        Guarded(_root, () => SecureFolder(_root));
        InspectChildren(_root, 1);
    }

    /// <summary>Runs one step; a failure is a warning about <paramref name="path"/> and the next step goes on.</summary>
    private void Guarded(string path, Action step)
    {
        try { step(); }
        catch (Exception ex) { _report.Warnings.Add($"{path} could not be protected completely: {ex.Message}"); }
    }

    // =================================================================================================================
    // Folders and their content
    // =================================================================================================================

    /// <summary>The data folder or its parent: exactly our permissions, a trusted owner, and a real folder rather than a link.</summary>
    private void SecureFolder(string path)
    {
        if (Entry.TryOpen(path) is { } existing)
        {
            bool link, folder, trusted;
            using (existing) { link = existing.IsLink; folder = existing.IsDirectory; trusted = _trusted.Contains(existing.Owner!); }
            // The agent never makes this a link (StateDirectory is there for another location).
            if (link) RemoveLink(path, folder);
            else if (!folder && !trusted)
            {
                File.Delete(path);
                _report.Changes.Add($"Deleted the file {path}, which was in the place of a folder");
            }
        }
        Directory.CreateDirectory(path);
        using var entry = Entry.Open(path);
        if (!entry.IsDirectory || entry.IsLink) throw new IOException("it is not a folder");
        if (_trusted.Contains(entry.Owner!) && SameAccess(entry.Security, _folderSecurity)) return;
        TakeOver(entry, _folderSecurity);
        _report.Changes.Add($"Set the permissions of {path}: only the service and administrators may write");
    }

    private void InspectChildren(string folder, int depth)
    {
        var packages = IsInPackages(folder);
        foreach (var path in Directory.GetFileSystemEntries(folder))
            Guarded(path, () => Inspect(path, depth, packages || (depth == 1 && IsNamed(path, PackagesFolder))));
    }

    private bool IsInPackages(string folder) =>
        folder.StartsWith(Path.Combine(_root, PackagesFolder), StringComparison.OrdinalIgnoreCase);

    private static bool IsNamed(string path, string name) => Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase);

    /// <param name="inPlace">Correct the permissions but move nothing (<see cref="PackagesFolder"/>).</param>
    private void Inspect(string path, int depth, bool inPlace)
    {
        var entry = Entry.TryOpen(path);
        if (entry is null)
        {
            // It exists but not even its owner can be read; nothing of ours looks like that.
            if (!inPlace) SetAside(path, Directory.Exists(path));
            return;
        }
        bool folder = entry.IsDirectory, corrected = false;
        try
        {
            if (entry.IsLink) { entry.Dispose(); RemoveLink(path, folder); return; }
            if (!folder && entry.LinkCount > 1)
            {
                // Another name of a file that may live anywhere: its permissions are not ours to change, only this name is.
                entry.Dispose();
                File.Delete(path);
                _report.Changes.Add($"Removed {path}, a second name of a file elsewhere");
                return;
            }

            if (depth == 1 && folder && IsNamed(path, SetAsideFolder))
            {
                if (_trusted.Contains(entry.Owner!) && SameAccess(entry.Security, _setAsideSecurity)) return;
                TakeOver(entry, _setAsideSecurity);
                return;
            }
            if (depth == 1 && !folder && IsNamed(path, CredentialFile) && _trusted.Contains(entry.Owner!))
            {
                // Written by a trusted account, but by earlier releases with an extra entry for the administrator who enrolled the
                // device from a console. The content is kept: it is encrypted for this machine, and a credential that does not
                // fit the configured organization, or that the cloud rejects, only makes the device enroll again.
                if (SameAccess(entry.Security, _secretFileSecurity)) return;
                TakeOver(entry, _secretFileSecurity);
                _report.Changes.Add($"Set the permissions of {path}: the service and administrators only");
                return;
            }

            if (!IsTrusted(entry))
            {
                // A folder is only a container: when the owner is trusted, correcting its permissions is enough and its content is
                // judged by itself. A file, or a folder somebody else owns, goes.
                if (!inPlace && (!folder || !_trusted.Contains(entry.Owner!)))
                {
                    entry.Dispose();
                    if (SetAside(path, folder)) return;
                    entry = Entry.Open(path);
                }
                TakeOver(entry, folder ? _childFolderSecurity : _childFileSecurity);
                corrected = true;
                if (depth <= AlwaysInspectedDepth) _report.Changes.Add($"Corrected the permissions of {path}");
            }
        }
        finally { entry.Dispose(); }

        if (!folder) return;
        if (depth < AlwaysInspectedDepth) InspectChildren(path, depth + 1);
        else if (corrected) _report.Remaining.Add((path, depth + 1));
    }

    private void RemoveLink(string path, bool folder)
    {
        // Both delete the link itself; the non-recursive form fails rather than touch anything behind it.
        if (folder) Directory.Delete(path, recursive: false); else File.Delete(path);
        _report.Changes.Add($"Removed the link {path}; what it pointed to is untouched");
    }

    /// <summary>
    /// Moves a distrusted entry to <see cref="SetAsideFolder"/>. A folder is moved as it is and never walked or deleted: its
    /// owner could still be changing what is in it. False when it is still there (a folder with open files in it).
    /// </summary>
    private bool SetAside(string path, bool folder)
    {
        try
        {
            var target = Path.Combine(_root, SetAsideFolder);
            Directory.CreateDirectory(target);
            using (var entry = Entry.Open(target))
            {
                if (entry.IsLink || !entry.IsDirectory) throw new IOException($"{target} is not a folder");
                if (!_trusted.Contains(entry.Owner!) || !SameAccess(entry.Security, _setAsideSecurity)) TakeOver(entry, _setAsideSecurity);
            }
            target = Path.Combine(target, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}-{Path.GetFileName(path)}");
            if (folder) Directory.Move(path, target); else File.Move(path, target);
            _report.Warnings.Add($"{path} was written, or could have been written, by an account other than the service or an administrator; it is not used and was moved to {target}");
            return true;
        }
        catch (Exception ex) when (!folder)
        {
            // The move matters less than that the service does not read it.
            File.Delete(path);
            _report.Warnings.Add($"{path} was written, or could have been written, by an account other than the service or an administrator; it was deleted ({ex.Message})");
            return true;
        }
        catch (Exception ex)
        {
            _report.Warnings.Add($"{path} belongs to an account other than the service or an administrator and could not be moved aside ({ex.Message}); its permissions are corrected in place");
            return false;
        }
    }

    // =================================================================================================================
    // Judging and setting permissions
    // =================================================================================================================

    private bool IsTrusted(Entry entry) => _trusted.Contains(entry.Owner!) && !GrantsWriteToOthers(entry.Security);

    /// <summary>Everything that changes a file or folder, its attributes or its permissions, or adds something to a folder.</summary>
    private const int WriteRights = 0x2 | 0x4 | 0x10 | 0x40 | 0x100 | 0x10000 | 0x40000 | 0x80000 | 0x10000000 | 0x40000000;

    private bool GrantsWriteToOthers(RawSecurityDescriptor security)
    {
        if (security.DiscretionaryAcl is not { } acl) return true;   // no list at all means everyone may do everything
        foreach (var ace in acl)
        {
            if (ace is not QualifiedAce { AceQualifier: AceQualifier.AccessAllowed } allow || (allow.AccessMask & WriteRights) == 0) continue;
            if (_trusted.Contains(allow.SecurityIdentifier)) continue;
            // Placeholders for whoever owns or creates an entry, which only trusted accounts can be here.
            if (allow.SecurityIdentifier.IsWellKnown(WellKnownSidType.CreatorOwnerSid) || allow.SecurityIdentifier.Value == "S-1-3-4") continue;
            return true;
        }
        return false;
    }

    private void TakeOver(Entry entry, byte[] access)
    {
        // The owner first: an owner can always change the permissions back.
        if (!_trusted.Contains(entry.Owner!))
        {
            var descriptor = new RawSecurityDescriptor(ControlFlags.SelfRelative, _policy.Owner, null, null, null);
            var bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            entry.Set(OWNER_SECURITY_INFORMATION, bytes);
        }
        entry.Set(DACL_SECURITY_INFORMATION, access);
    }

    /// <summary>Whether the entry has exactly the wanted access list, whatever order it is in.</summary>
    private static bool SameAccess(RawSecurityDescriptor actual, byte[] wanted)
    {
        var target = new RawSecurityDescriptor(wanted, 0);
        if ((actual.ControlFlags & ControlFlags.DiscretionaryAclProtected) != (target.ControlFlags & ControlFlags.DiscretionaryAclProtected)) return false;
        return actual.DiscretionaryAcl is { } acl && Describe(acl).SetEquals(Describe(target.DiscretionaryAcl!));

        static HashSet<string> Describe(RawAcl acl) =>
            [.. acl.Cast<GenericAce>().Select(a => a is KnownAce k ? $"{k.AceType}|{k.AceFlags}|{k.AccessMask:x}|{k.SecurityIdentifier}" : $"{a.AceType}|?")];
    }

    /// <summary>A security descriptor with only an access list: full control and read &amp; execute for the policy's accounts.</summary>
    private byte[] Descriptor(string control, string inheritance, IReadOnlyList<SecurityIdentifier> readers)
    {
        var sddl = $"D:{control}" +
                   string.Concat(_policy.FullControl.Select(s => $"(A;{inheritance};0x1f01ff;;;{s.Value})")) +
                   string.Concat(readers.Select(s => $"(A;{inheritance};0x1200a9;;;{s.Value})"));
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    // =================================================================================================================
    // Win32
    // =================================================================================================================

    /// <summary>
    /// One file or folder, opened itself even when it is a link. Its nature, its owner and its permissions are read and set
    /// through the same handle, so they always concern the same object. Setting them this way does not propagate.
    /// </summary>
    private sealed class Entry : IDisposable
    {
        private readonly SafeFileHandle _handle;

        private Entry(SafeFileHandle handle)
        {
            _handle = handle;
            if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out FILE_ATTRIBUTE_TAG_INFO tag, Marshal.SizeOf<FILE_ATTRIBUTE_TAG_INFO>())
                || !GetFileInformationByHandleEx(handle, FileStandardInfo, out FILE_STANDARD_INFO standard, Marshal.SizeOf<FILE_STANDARD_INFO>()))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            IsDirectory = standard.Directory != 0;
            LinkCount = standard.NumberOfLinks;
            // Only tags that stand for another name are links; compression and deduplication use reparse points as well.
            IsLink = (tag.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0 && (tag.ReparseTag & 0x20000000) != 0;
            Security = Read();
        }

        public bool IsDirectory { get; }
        public bool IsLink { get; }
        public uint LinkCount { get; }
        public RawSecurityDescriptor Security { get; }
        public SecurityIdentifier? Owner => Security.Owner ?? new SecurityIdentifier(WellKnownSidType.NullSid, null);

        /// <summary>Null when the entry does not exist or cannot be opened.</summary>
        public static Entry? TryOpen(string path)
        {
            var handle = CreateFileW(path, READ_CONTROL | WRITE_DAC | WRITE_OWNER | FILE_READ_ATTRIBUTES, 7, 0, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, 0);
            // Enough to judge it, for an account that may not change it.
            if (handle.IsInvalid) handle = CreateFileW(path, READ_CONTROL | FILE_READ_ATTRIBUTES, 7, 0, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, 0);
            if (handle.IsInvalid) return null;
            try { return new Entry(handle); }
            catch { handle.Dispose(); throw; }
        }

        public static Entry Open(string path) =>
            TryOpen(path) ?? throw new Win32Exception(Marshal.GetLastPInvokeError());

        private RawSecurityDescriptor Read()
        {
            const uint what = OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION;
            GetKernelObjectSecurity(_handle, what, null, 0, out var needed);
            var bytes = new byte[Math.Max(needed, 1)];
            if (!GetKernelObjectSecurity(_handle, what, bytes, bytes.Length, out _)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new RawSecurityDescriptor(bytes, 0);
        }

        public void Set(uint what, byte[] descriptor)
        {
            if (!SetKernelObjectSecurity(_handle, what, descriptor)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        public void Dispose() => _handle.Dispose();
    }

    /// <summary>
    /// The privileges with which SYSTEM and administrators reach a file whose own permissions shut them out, switched on for
    /// the duration of the work. An account that does not hold them (a test) simply goes without.
    /// </summary>
    private sealed class TokenPrivileges : IDisposable
    {
        private static readonly string[] Names = ["SeBackupPrivilege", "SeRestorePrivilege", "SeTakeOwnershipPrivilege"];
        private readonly List<LUID> _enabled = [];

        public static TokenPrivileges Enable()
        {
            var result = new TokenPrivileges();
            foreach (var name in Names)
                if (LookupPrivilegeValueW(null, name, out var luid) && Adjust(luid, on: true, out var wasOff) && wasOff) result._enabled.Add(luid);
            return result;
        }

        public void Dispose()
        {
            foreach (var luid in _enabled) Adjust(luid, on: false, out _);
        }

        private static bool Adjust(LUID luid, bool on, out bool wasOff)
        {
            wasOff = false;
            using var process = Process.GetCurrentProcess();
            if (!OpenProcessToken(process.Handle, 0x0020 | 0x0008, out var token)) return false;
            using (token)
            {
                var wanted = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = on ? 2u : 0u };
                if (!AdjustTokenPrivileges(token, false, ref wanted, Marshal.SizeOf<TOKEN_PRIVILEGES>(), out var previous, out _)) return false;
                if (Marshal.GetLastPInvokeError() != 0) return false;   // ERROR_NOT_ALL_ASSIGNED: the account does not hold it
                wasOff = previous.Count == 1 && (previous.Attributes & 2) == 0;
                return true;
            }
        }
    }

    private const uint READ_CONTROL = 0x20000, WRITE_DAC = 0x40000, WRITE_OWNER = 0x80000, FILE_READ_ATTRIBUTES = 0x80;
    private const uint OPEN_EXISTING = 3, FILE_FLAG_BACKUP_SEMANTICS = 0x02000000, FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint OWNER_SECURITY_INFORMATION = 1, DACL_SECURITY_INFORMATION = 4;
    private const int FileStandardInfo = 1, FileAttributeTagInfo = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ATTRIBUTE_TAG_INFO { public uint FileAttributes, ReparseTag; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_STANDARD_INFO
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint Count; public LUID Luid; public uint Attributes; }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FILE_ATTRIBUTE_TAG_INFO info, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FILE_STANDARD_INFO info, int size);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetKernelObjectSecurity(SafeFileHandle handle, uint what, [Out] byte[]? descriptor, int length, out int needed);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetKernelObjectSecurity(SafeFileHandle handle, uint what, byte[] descriptor);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(string? system, string name, out LUID luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TOKEN_PRIVILEGES wanted, int length, out TOKEN_PRIVILEGES previous, out int needed);
}
