using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Arkimentum.AppMonitor.Models;
using Microsoft.Win32.SafeHandles;

namespace Arkimentum.AppMonitor.Ipc;

public enum PipeServerVerdict
{
    /// <summary>The service, or a copy of it this same user runs in a console.</summary>
    Trusted,
    /// <summary>The check could not be made; the client carries on.</summary>
    Unknown,
    /// <summary>The pipe belongs to another account.</summary>
    Foreign,
}

/// <summary>
/// Whom a pipe client has reached. A tray agent runs unelevated, and a standard user may not open a SYSTEM process at all
/// (OpenProcess is refused even for the limited rights), so the server's token and image path are out of reach. Two things
/// can be read without any rights: the owner of the pipe object, which Windows stamps on it when it is created (a process
/// can only name its own user or a group it owns objects as, so nobody but SYSTEM and elevated administrators gets
/// "Administrators" there), and the process id of the server, to compare with the one the Service Control Manager has for
/// the registered service.
/// </summary>
internal static partial class PipeServerIdentity
{
    internal readonly record struct Check(PipeServerVerdict Verdict, string Reason);

    /// <summary>
    /// The rule. Pure. A process id that differs from the service's is no reason to refuse (the service may just have been
    /// restarted, or runs in a console); an owner that is another ordinary account is the only one.
    /// </summary>
    internal static Check Evaluate(SecurityIdentifier? pipeOwner, SecurityIdentifier? currentUser, int? serverProcessId, int? serviceProcessId)
    {
        if (serverProcessId is > 0 && serverProcessId == serviceProcessId)
            return new(PipeServerVerdict.Trusted, "it is the registered service");
        if (pipeOwner is null) return new(PipeServerVerdict.Unknown, "the owner of the pipe could not be read");
        if (pipeOwner.IsWellKnown(WellKnownSidType.LocalSystemSid) || pipeOwner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
            return new(PipeServerVerdict.Trusted, "it runs as SYSTEM or as an elevated administrator");
        if (currentUser is null) return new(PipeServerVerdict.Unknown, "the current user could not be determined");
        return pipeOwner == currentUser
            ? new(PipeServerVerdict.Trusted, "it runs as the current user")
            : new(PipeServerVerdict.Foreign, $"it belongs to {pipeOwner.Value}, which is neither the service nor the current user");
    }

    /// <summary>Gathers what <see cref="Evaluate"/> needs. Every part that fails is left out; nothing is sent to the server.</summary>
    internal static Check CheckServer(NamedPipeClientStream pipe)
    {
        SecurityIdentifier? owner = null, me = null;
        int? server = null, service = null;
        try { owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier; } catch (Exception) { }
        try { using var identity = WindowsIdentity.GetCurrent(); me = identity.User; } catch (Exception) { }
        try { if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid)) server = pid; } catch (Exception) { }
        try { service = ServiceProcessId(AgentSettings.ServiceName); } catch (Exception) { }
        return Evaluate(owner, me, server, service);
    }

    /// <summary>Process id of a running service, or null. Any user may query a service's status.</summary>
    internal static int? ServiceProcessId(string serviceName)
    {
        var manager = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (manager == 0) return null;
        try
        {
            var service = OpenServiceW(manager, serviceName, SERVICE_QUERY_STATUS);
            if (service == 0) return null;
            try
            {
                return QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _) && status.dwProcessId > 0
                    ? status.dwProcessId
                    : null;
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public int dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint, dwProcessId, dwServiceFlags;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int serverProcessId);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenServiceW(IntPtr manager, string serviceName, uint desiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatusEx(IntPtr service, int infoLevel, out SERVICE_STATUS_PROCESS status, int size, out int needed);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(IntPtr handle);
}
