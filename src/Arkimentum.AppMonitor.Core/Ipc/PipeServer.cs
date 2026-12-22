using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Native;
using Microsoft.Extensions.Logging;

namespace Arkimentum.AppMonitor.Ipc;

/// <summary>Identity of a connected tray agent, established from the pipe itself (not from the Hello message).</summary>
public sealed class PipeClientConnection
{
    public required string ConnectionId { get; init; }
    public int SessionId { get; internal set; }
    public string? UserSid { get; internal set; }
    public string? UserName { get; internal set; }
    /// <summary>What the client declared in its Hello, as far as the service accepts it (<see cref="PipeServer.AcceptKind"/>); defaults to a tray agent.</summary>
    public IpcClientKind Kind { get; set; } = IpcClientKind.Tray;
    public bool IsTray => Kind == IpcClientKind.Tray;
    public DateTimeOffset ConnectedUtc { get; } = DateTimeOffset.UtcNow;
    /// <summary>The client process's token has the Administrators group enabled, i.e. it runs elevated.</summary>
    internal bool IsElevatedAdministrator { get; set; }
    internal NamedPipeServerStream? Pipe { get; set; }
    internal StreamWriter? Writer { get; set; }
    internal SemaphoreSlim WriteLock { get; } = new(1, 1);
    public override string ToString() => $"{UserName ?? UserSid ?? "?"}@session{SessionId}{(Kind == IpcClientKind.Tray ? "" : $" ({Kind})")}";
}

/// <summary>Limits the pipe server puts on its clients. The defaults are what the service uses; tests shorten them.</summary>
internal sealed record PipeServerLimits
{
    /// <summary>How long one message may take to send, waiting for the previous one included. A client that has stopped reading is disconnected.</summary>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>How long a client may stay connected without sending its first message (a tray sends Hello at once).</summary>
    public TimeSpan FirstMessageTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>The largest legitimate message is a user's winget package list: a few hundred KB for a thousand packages.</summary>
    public int MaxLineChars { get; init; } = 4 * 1024 * 1024;
    /// <summary>A user has one tray agent per session and perhaps an admin console.</summary>
    public int MaxConnectionsPerUser { get; init; } = 16;
    /// <summary>How long to wait before trying to create the pipe again.</summary>
    public TimeSpan ClaimRetry { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Multi-client named-pipe server hosted by the service. The pipe ACL allows any authenticated local user to connect;
/// the caller's SID/session is determined from the client process's own token so a client cannot spoof another user.
/// </summary>
public sealed class PipeServer : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly string _pipeName;
    private readonly PipeServerLimits _limits;
    /// <summary>Identified clients: the ones that receive messages.</summary>
    private readonly ConcurrentDictionary<string, PipeClientConnection> _clients = new();
    /// <summary>Every open connection, including those that have not sent anything yet.</summary>
    private readonly ConcurrentDictionary<string, PipeClientConnection> _open = new();
    private readonly string? _ownSid;
    private readonly bool _isSystem;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public PipeServer(ILogger<PipeServer> logger, string pipeName = AgentSettings.PipeName) : this(logger, pipeName, new PipeServerLimits()) { }

    internal PipeServer(ILogger logger, string pipeName, PipeServerLimits limits)
    {
        _logger = logger;
        _pipeName = pipeName;
        _limits = limits;
        using var identity = WindowsIdentity.GetCurrent();
        _ownSid = identity.User?.Value;
        _isSystem = identity.IsSystem;
    }

    public event Func<PipeClientConnection, IpcMessage, Task>? MessageReceived;
    public event Func<PipeClientConnection, Task>? ClientConnected;
    public event Func<PipeClientConnection, Task>? ClientDisconnected;

    public IReadOnlyCollection<PipeClientConnection> Clients => _clients.Values.ToArray();

    public void Start()
    {
        if (_acceptLoop is not null) return;
        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    // =================================================================================================================
    // The pipe object
    // =================================================================================================================

    /// <summary>
    /// Who may use the pipe: authenticated users connect, read and write; only the service's own account creates further
    /// instances. The agent is strictly local, so network logons are denied. <paramref name="server"/> is the account
    /// the service runs as.
    /// </summary>
    internal static PipeSecurity CreateSecurity(WindowsIdentity server)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var ps = new PipeSecurity();
        // Never deny the server itself: a test run started from a remote shell carries the NETWORK group too.
        if (!HasGroup(server, network))
            ps.AddAccessRule(new PipeAccessRule(network, PipeAccessRights.FullControl, AccessControlType.Deny));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(administrators, PipeAccessRights.FullControl, AccessControlType.Allow));
        // Console mode as an ordinary user: neither of the two rules above lets this process create its next instance.
        if (!server.IsSystem && !HasGroup(server, administrators) && server.User is { } user)
            ps.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return ps;
    }

    /// <summary>The group is in the token and enabled (<see cref="WindowsIdentity.Groups"/> leaves out deny-only groups).</summary>
    private static bool HasGroup(WindowsIdentity identity, SecurityIdentifier group) => identity.Groups?.Contains(group) == true;

    private NamedPipeServerStream CreateInstance(bool first)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            64 * 1024, 64 * 1024, CreateSecurity(identity));
    }

    /// <summary>
    /// The listening instance when there is none: the name must be free, so the service never joins a pipe another process
    /// created. Only while a client is still connected to this server is the name known to be its own.
    /// </summary>
    private NamedPipeServerStream ClaimName()
    {
        try { return CreateInstance(first: true); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && !_open.IsEmpty) { return CreateInstance(first: false); }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        NamedPipeServerStream? listener = null;
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? taken = null;
            try
            {
                listener ??= ClaimName();
                if (failures > 0) _logger.LogInformation("The pipe {Pipe} is available again; tray agents can connect", _pipeName);
                failures = 0;

                var connected = true;
                try { await listener.WaitForConnectionAsync(ct).ConfigureAwait(false); }
                catch (IOException ex)
                {
                    // The client connected and was gone again before the wait saw it.
                    _logger.LogDebug(ex, "A pipe client disconnected while connecting");
                    connected = false;
                }

                // The next instance exists before this one is handed over: while there is always one, the name stays ours.
                taken = listener;
                listener = null;
                try { listener = CreateInstance(first: false); }
                finally
                {
                    var pipe = taken;
                    taken = null;
                    if (connected) _ = Task.Run(() => HandleClientAsync(pipe, ct), CancellationToken.None);
                    else pipe.Dispose();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                listener?.Dispose();
                listener = null;
                // Taken by another process (a second copy of the service in console mode, for one): say so once loudly, then
                // every ten minutes or so, and keep trying - scans and scheduled installs do not need the pipe.
                if (failures++ % 120 == 0)
                    _logger.LogError(ex, "The pipe {Pipe} could not be created{Hint}; tray agents cannot connect until it can. Retrying", _pipeName,
                        ex is UnauthorizedAccessException ? " because another process already uses that name" : "");
                try { await Task.Delay(_limits.ClaimRetry, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }
        listener?.Dispose();
    }

    // =================================================================================================================
    // One client
    // =================================================================================================================

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var conn = new PipeClientConnection { ConnectionId = Guid.NewGuid().ToString("N"), Pipe = pipe };
        var registered = false;
        using var firstMessage = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            conn.SessionId = NativeMethods.GetNamedPipeClientSessionId(pipe.SafePipeHandle) ?? -1;
            conn.Writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            ResolveIdentityFromProcess(pipe, conn);
            _open[conn.ConnectionId] = conn;
            LimitConnections(conn);

            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 64 * 1024, leaveOpen: true);
            var lines = new BoundedLineReader(reader, _limits.MaxLineChars);
            firstMessage.CancelAfter(_limits.FirstMessageTimeout);
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var line = await lines.ReadLineAsync(registered ? ct : firstMessage.Token).ConfigureAwait(false);
                if (line is null) break;

                if (!registered)
                {
                    // Establish who is on the other end from the OS, not from the message payload. Impersonating a
                    // named-pipe client is only possible once data has been read from it, hence after the first line.
                    if (conn.UserSid is null) ResolveIdentityByImpersonation(pipe, conn);
                    // RunAsClient reverts the impersonation itself; this is the safety net for the day it does not,
                    // because the thread carries on to run handlers, saves and installs for the SYSTEM service.
                    Native.ImpersonationGuard.RevertIfImpersonating(_logger, "pipe client identification");
                    registered = true;
                    _clients[conn.ConnectionId] = conn;
                    _logger.LogInformation("Tray agent connected: {Client}", conn);
                    if (ClientConnected is { } onConnected) await onConnected(conn).ConfigureAwait(false);
                }

                IpcMessage? msg;
                try { msg = IpcJson.Deserialize(line); }
                catch (Exception ex) { _logger.LogWarning(ex, "Bad message from {Client}", conn); continue; }
                if (msg is null) continue;
                if (msg is HelloMessage hello)
                {
                    var kind = AcceptKind(hello.ClientKind, conn.IsElevatedAdministrator, conn.UserSid, _ownSid, _isSystem);
                    if (kind != hello.ClientKind)
                        _logger.LogWarning("Client {Client} identifies as {Claimed} but does not run elevated; it is treated as {Kind}", conn, hello.ClientKind, kind);
                    if (kind != conn.Kind)
                    {
                        conn.Kind = kind;
                        _logger.LogInformation("Client {Client} identifies as {Kind}", conn, conn.Kind);
                    }
                }
                if (MessageReceived is { } handler)
                {
                    Native.ImpersonationGuard.RevertIfImpersonating(_logger, $"before handling {msg.GetType().Name} from {conn}");
                    try { await handler(conn, msg).ConfigureAwait(false); }
                    catch (Exception ex) { _logger.LogError(ex, "Handler failed for {Type} from {Client}", msg.GetType().Name, conn); }
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
                _logger.LogInformation("Pipe client {Client} sent nothing within {Seconds} s; disconnected", conn, (int)_limits.FirstMessageTimeout.TotalSeconds);
        }
        catch (InvalidDataException ex) { _logger.LogWarning("Pipe client {Client} disconnected: {Reason}", conn, ex.Message); }
        catch (IOException) { }
        catch (ObjectDisposedException) { /* disconnected by Disconnect */ }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Pipe client {Client} failed", conn);
        }
        finally
        {
            _clients.TryRemove(conn.ConnectionId, out _);
            conn.Writer = null;
            try { pipe.Dispose(); } catch { }
            _open.TryRemove(conn.ConnectionId, out _);
            if (registered)
            {
                _logger.LogInformation("Tray agent disconnected: {Client}", conn);
                if (ClientDisconnected is { } onDisconnected) { try { await onDisconnected(conn).ConfigureAwait(false); } catch { } }
            }
        }
    }

    /// <summary>
    /// What a client is, given what it claims. An admin client may ask for more than a tray, so the claim only counts for an
    /// elevated administrator, or - when the service itself is a test run under a user's account - for that same user.
    /// Anything else becomes an <see cref="IpcClientKind.Observer"/>: still connected, but neither an admin client nor
    /// mistaken for the user's tray agent. Pure.
    /// </summary>
    public static IpcClientKind AcceptKind(IpcClientKind claimed, bool elevatedAdministrator, string? clientSid, string? serverSid, bool serverIsSystem) => claimed switch
    {
        IpcClientKind.Tray => IpcClientKind.Tray,
        IpcClientKind.Admin when elevatedAdministrator => IpcClientKind.Admin,
        IpcClientKind.Admin when !serverIsSystem && clientSid is not null && string.Equals(clientSid, serverSid, StringComparison.OrdinalIgnoreCase) => IpcClientKind.Admin,
        _ => IpcClientKind.Observer,
    };

    /// <summary>
    /// Keeps one user from holding any number of connections. The oldest one goes, not the new one: connections left behind
    /// must not keep the user's real tray agent out.
    /// </summary>
    private void LimitConnections(PipeClientConnection added)
    {
        var sameUser = _open.Values.Where(c => string.Equals(c.UserSid, added.UserSid, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.ConnectedUtc).ToList();
        foreach (var surplus in sameUser.Where(c => c != added).Take(sameUser.Count - _limits.MaxConnectionsPerUser))
            Disconnect(surplus, $"the user has more than {_limits.MaxConnectionsPerUser} connections");
    }

    /// <summary>Ends a connection from outside its read loop: disposing the pipe ends the loop, which cleans up.</summary>
    private void Disconnect(PipeClientConnection conn, string reason)
    {
        _logger.LogWarning("Disconnecting pipe client {Client}: {Reason}", conn, reason);
        // Out of the list at once, so nothing else is sent to it while the read loop winds down.
        _clients.TryRemove(conn.ConnectionId, out _);
        conn.Writer = null;
        try { conn.Pipe?.Dispose(); } catch (Exception ex) { _logger.LogDebug(ex, "Closing the pipe of {Client} failed", conn); }
    }

    /// <summary>
    /// Establishes who is on the other end from the OS, never from the message payload, so a client cannot claim to
    /// be another user. The kernel tells us the client's process id; that process's own token carries the account.
    ///
    /// <para>
    /// This deliberately does NOT use <see cref="NamedPipeServerStream.RunAsClient"/>. On .NET 10 the impersonation it
    /// performs leaks into the execution context of the async flow: the calling thread is reverted, but every
    /// continuation after the next await - and every task started from them - runs impersonating the client. In the
    /// SYSTEM service that meant "access denied" on its own state file, an App Installer folder it could not list,
    /// and installers launched into the user's session that then asked for UAC. Reproduced with a 60-line program;
    /// the process-token route below shows no trace of it. The impersonating call is kept only as a fallback and is
    /// then confined to a thread whose execution context does not flow back.
    /// </para>
    /// </summary>
    private void ResolveIdentityFromProcess(NamedPipeServerStream pipe, PipeClientConnection conn)
    {
        try
        {
            if (NativeMethods.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid))
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (NativeMethods.OpenProcessToken(process.Handle, NativeMethods.TOKEN_QUERY, out var token))
                {
                    using (token)
                    using (var id = new WindowsIdentity(token.DangerousGetHandle()))
                    {
                        var elevated = HasGroup(id, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
                        conn.UserSid = id.User?.Value;
                        conn.UserName = id.Name;
                        conn.IsElevatedAdministrator = elevated;
                    }
                }
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Reading the pipe client's process token failed; falling back to impersonation"); }
    }

    /// <summary>The fallback of <see cref="ResolveIdentityFromProcess"/>. Such a client is never taken for an elevated administrator.</summary>
    private void ResolveIdentityByImpersonation(NamedPipeServerStream pipe, PipeClientConnection conn)
    {
        try
        {
            string? sid = null, name = null;
            Exception? failure = null;
            using (ExecutionContext.SuppressFlow())
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        pipe.RunAsClient(() =>
                        {
                            using var id = WindowsIdentity.GetCurrent();
                            sid = id.User?.Value;
                            name = id.Name;
                        });
                    }
                    catch (Exception ex) { failure = ex; }
                }) { IsBackground = true, Name = "pipe-client-identity" };
                thread.Start();
                thread.Join();
            }
            if (failure is not null) throw failure;
            conn.UserSid = sid;
            conn.UserName = name;
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not determine the identity of the pipe client in session {Session}", conn.SessionId); }
    }

    // =================================================================================================================
    // Sending
    // =================================================================================================================

    /// <summary>
    /// Sends one message; false when the client is gone. Never waits longer than the send timeout: callers hold locks and
    /// wait in turn, so a client that has stopped reading its pipe is disconnected instead (a tray agent reconnects).
    /// </summary>
    public async Task<bool> SendAsync(PipeClientConnection conn, IpcMessage message, CancellationToken ct = default)
    {
        if (conn.Writer is null) return false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_limits.SendTimeout);
        var writing = false;
        try
        {
            await conn.WriteLock.WaitAsync(limit.Token).ConfigureAwait(false);
            try
            {
                // Read again: the connection may have ended while this message waited for the previous one.
                if (conn.Writer is not { } writer) return false;
                var line = IpcJson.Serialize(message);
                writing = true;
                await writer.WriteLineAsync(line.AsMemory(), limit.Token).ConfigureAwait(false);
                return true;
            }
            finally { conn.WriteLock.Release(); }
        }
        catch (OperationCanceledException)
        {
            // A write that was cut short has left part of a line in the pipe, so the connection is over in either case.
            if (!ct.IsCancellationRequested) Disconnect(conn, $"it has not taken a {message.GetType().Name} within {_limits.SendTimeout.TotalSeconds:0.#} s");
            else if (writing) Disconnect(conn, "sending to it was cancelled");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Send to {Client} failed", conn);
            return false;
        }
    }

    /// <summary>
    /// Sends every client its own message, side by side, so one that has stopped reading delays the rest of the caller's work
    /// by one send timeout at most and the other clients not at all. Never throws.
    /// </summary>
    public async Task BroadcastAsync(Func<PipeClientConnection, IpcMessage?> factory, CancellationToken ct = default)
    {
        var sends = new List<Task<bool>>();
        foreach (var c in _clients.Values)
        {
            try
            {
                if (factory(c) is { } msg) sends.Add(SendAsync(c, msg, ct));
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Building the message for {Client} failed", c); }
        }
        try { await Task.WhenAll(sends).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Broadcast failed"); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        if (_acceptLoop is not null) { try { await _acceptLoop.ConfigureAwait(false); } catch { } }
        _cts.Dispose();
    }
}
