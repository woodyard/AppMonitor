using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Arkimentum.AppMonitor.Ipc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>What the pipe server does with clients that do not behave, and how a client decides whom it has reached. Always on a pipe name of its own.</summary>
public class PipeHardeningTests
{
    private readonly string _name = "ArkimentumTest-" + Guid.NewGuid().ToString("N");
    private readonly Log _log = new();

    private sealed class Log : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format) => Lines.Enqueue((level, format(state, ex)));
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "timed out waiting: " + what);
            await Task.Delay(20);
        }
    }

    private async Task<NamedPipeClientStream> Connect(bool hello = true)
    {
        var pipe = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(10_000);
        if (hello) await pipe.WriteAsync(Encoding.UTF8.GetBytes(IpcJson.Serialize(new HelloMessage { AgentVersion = "test" }) + "\n"));
        return pipe;
    }

    /// <summary>True when the server closes the connection within the time (nothing else is read in these tests).</summary>
    private static async Task<bool> Closed(NamedPipeClientStream pipe, int seconds = 10)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            var buffer = new byte[64 * 1024];
            while (await pipe.ReadAsync(buffer, limit.Token) > 0) { }
            return true;
        }
        catch (IOException) { return true; }
        catch (OperationCanceledException) { return false; }
    }

    [Fact]
    public async Task A_client_that_stops_reading_is_disconnected_and_does_not_hold_up_the_others()
    {
        await using var server = new PipeServer(_log, _name, new PipeServerLimits { SendTimeout = TimeSpan.FromSeconds(3) });
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ClientDisconnected += _ => { gone.TrySetResult(); return Task.CompletedTask; };
        server.Start();
        await using var stuck = await Connect();
        await Until(() => server.Clients.Count == 1, "first client");
        var stuckConnection = server.Clients.Single();
        await using var good = await Connect();
        await Until(() => server.Clients.Count == 2, "second client");

        // Far more than the pipe buffers; the good client reads it, the other never does.
        var big = new AckMessage { Message = new string('x', 3_000_000) };
        var reader = new StreamReader(good);
        var clock = Stopwatch.StartNew();
        var broadcast = server.BroadcastAsync(_ => big);
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"the good client waited {clock.Elapsed}");
        Assert.True(line!.Length > 3_000_000);

        // A second message waits for the first one's lock, and is bound by the same time.
        Assert.False(await server.SendAsync(stuckConnection, big).WaitAsync(TimeSpan.FromSeconds(10)));
        await broadcast.WaitAsync(TimeSpan.FromSeconds(10));
        await gone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(stuckConnection, server.Clients);
        Assert.Single(server.Clients);
        Assert.Contains(_log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("Disconnecting"));
        Assert.True(await server.SendAsync(server.Clients.Single(), new AckMessage()));
    }

    [Fact]
    public async Task Broadcasting_never_throws()
    {
        await using var server = new PipeServer(_log, _name, new PipeServerLimits());
        server.Start();
        await using var client = await Connect();
        await Until(() => server.Clients.Count == 1, "client");
        await server.BroadcastAsync(_ => throw new InvalidOperationException("factory"));
        await server.BroadcastAsync(_ => new AckMessage(), new CancellationToken(canceled: true));
        await server.BroadcastAsync(_ => null);
    }

    [Fact]
    public async Task A_client_that_says_nothing_is_disconnected_and_one_that_has_spoken_is_not()
    {
        await using var server = new PipeServer(_log, _name, new PipeServerLimits { FirstMessageTimeout = TimeSpan.FromMilliseconds(700) });
        server.Start();
        await using var tray = await Connect();
        await using var silent = await Connect(hello: false);
        Assert.True(await Closed(silent));
        await Task.Delay(1000);
        Assert.Single(server.Clients);
        Assert.False(await Closed(tray, seconds: 1));
    }

    [Fact]
    public async Task A_message_without_end_is_cut_off_and_a_long_one_is_not()
    {
        await using var server = new PipeServer(_log, _name, new PipeServerLimits { MaxLineChars = 200_000 });
        var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.MessageReceived += (_, m) => { if (m is UserPackageListResultMessage list) received.TrySetResult(list.Error!.Length); return Task.CompletedTask; };
        server.Start();

        await using var good = await Connect();
        await good.WriteAsync(Encoding.UTF8.GetBytes(IpcJson.Serialize(new UserPackageListResultMessage { Error = new string('e', 150_000) }) + "\n"));
        Assert.Equal(150_000, await received.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        await using var endless = await Connect();
        var chunk = Encoding.UTF8.GetBytes(new string('a', 50_000));
        await Assert.ThrowsAnyAsync<IOException>(async () => { for (var i = 0; i < 1000; i++) await endless.WriteAsync(chunk).AsTask().WaitAsync(TimeSpan.FromSeconds(10)); });
        await Until(() => server.Clients.Count == 1, "the endless client to go");
    }

    [Fact]
    public async Task Lines_are_split_like_a_text_reader_does()
    {
        var text = "one\r\ntwo\n\n" + new string('z', 40_000) + "\nlast";
        var expected = new StringReader(text);
        var actual = new BoundedLineReader(new StringReader(text), 50_000);
        while (expected.ReadLine() is { } line) Assert.Equal(line, await actual.ReadLineAsync(default));
        Assert.Null(await actual.ReadLineAsync(default));
        await Assert.ThrowsAsync<InvalidDataException>(() => new BoundedLineReader(new StringReader(text), 30_000 - 1).Drain());
    }

    [Fact]
    public async Task Too_many_connections_of_one_user_cost_the_oldest_one()
    {
        await using var server = new PipeServer(_log, _name, new PipeServerLimits { MaxConnectionsPerUser = 3 });
        server.Start();
        var clients = new List<NamedPipeClientStream>();
        for (var i = 0; i < 4; i++)
        {
            clients.Add(await Connect());
            var expected = Math.Min(i + 1, 3);
            await Until(() => server.Clients.Count == expected, $"client {i}");
            await Task.Delay(30);
        }
        Assert.True(await Closed(clients[0]));
        Assert.False(await Closed(clients[3], seconds: 1));
        Assert.Equal(3, server.Clients.Count);
        clients.ForEach(c => c.Dispose());
    }

    [Fact]
    public async Task A_name_that_is_taken_is_reported_and_claimed_as_soon_as_it_is_free()
    {
        var other = new NamedPipeServerStream(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var server = new PipeServer(_log, _name, new PipeServerLimits { ClaimRetry = TimeSpan.FromMilliseconds(100) });
        server.Start();
        await Until(() => _log.Lines.Any(l => l.Level == LogLevel.Error && l.Text.Contains("already uses that name")), "the report");
        await Task.Delay(500);
        Assert.Single(_log.Lines, l => l.Level == LogLevel.Error);
        other.Dispose();
        await using var client = await Connect();
        await Until(() => server.Clients.Count == 1, "client");
    }

    [Fact]
    public void Users_may_connect_but_not_serve_and_the_network_is_denied()
    {
        using var me = WindowsIdentity.GetCurrent();
        var rules = PipeServer.CreateSecurity(me).GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        var users = Assert.Single(rules, r => r.IdentityReference.Value == "S-1-5-11");
        Assert.Equal(0, (int)(users.PipeAccessRights & (PipeAccessRights.CreateNewInstance | PipeAccessRights.ChangePermissions | PipeAccessRights.TakeOwnership)));
        // A tray agent reads the owner of the pipe to recognize the service.
        Assert.True(users.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite));
        Assert.True(users.PipeAccessRights.HasFlag(PipeAccessRights.ReadPermissions));
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-18" && r.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
        if (me.Groups?.Contains(new SecurityIdentifier(WellKnownSidType.NetworkSid, null)) != true)
            Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-2" && r.AccessControlType == AccessControlType.Deny);
    }

    [Theory]
    [InlineData(IpcClientKind.Tray, false, "u", "s", true, IpcClientKind.Tray)]
    [InlineData(IpcClientKind.Tray, true, "u", "s", true, IpcClientKind.Tray)]
    [InlineData(IpcClientKind.Admin, true, "u", "s", true, IpcClientKind.Admin)]
    [InlineData(IpcClientKind.Admin, false, "u", "s", true, IpcClientKind.Observer)]
    [InlineData(IpcClientKind.Admin, false, "u", "u", true, IpcClientKind.Observer)]
    [InlineData(IpcClientKind.Admin, false, "u", "u", false, IpcClientKind.Admin)]
    [InlineData(IpcClientKind.Admin, false, "v", "u", false, IpcClientKind.Observer)]
    [InlineData(IpcClientKind.Admin, false, null, null, false, IpcClientKind.Observer)]
    [InlineData(IpcClientKind.Observer, true, "u", "s", true, IpcClientKind.Observer)]
    [InlineData((IpcClientKind)7, true, "u", "s", true, IpcClientKind.Observer)]
    public void An_admin_client_has_to_run_elevated(IpcClientKind claimed, bool elevated, string? client, string? server, bool system, IpcClientKind expected) =>
        Assert.Equal(expected, PipeServer.AcceptKind(claimed, elevated, client, server, system));

    // ---------------------------------------------------------------------------------------------- the client's side

    private const string Alice = "S-1-5-21-1-2-3-1001", Bob = "S-1-12-1-1-2-3-4", System = "S-1-5-18", Admins = "S-1-5-32-544";

    [Theory]
    // The installed service: SYSTEM's objects belong to Administrators (or SYSTEM); the process ids agree.
    [InlineData(Admins, Alice, 10, 10, PipeServerVerdict.Trusted)]
    [InlineData(System, Alice, 10, 10, PipeServerVerdict.Trusted)]
    // Restarted between the two questions, not registered, run in an elevated console, or a part could not be read.
    [InlineData(Admins, Alice, 11, 10, PipeServerVerdict.Trusted)]
    [InlineData(Admins, Alice, 11, null, PipeServerVerdict.Trusted)]
    [InlineData(System, Alice, null, null, PipeServerVerdict.Trusted)]
    [InlineData(null, Alice, 10, 10, PipeServerVerdict.Trusted)]
    [InlineData(Admins, null, null, null, PipeServerVerdict.Trusted)]
    // Console mode under the same account.
    [InlineData(Alice, Alice, 11, null, PipeServerVerdict.Trusted)]
    [InlineData(Alice, Alice, 11, 10, PipeServerVerdict.Trusted)]
    // Nothing to go by: carry on.
    [InlineData(null, Alice, 11, 10, PipeServerVerdict.Unknown)]
    [InlineData(null, null, null, null, PipeServerVerdict.Unknown)]
    [InlineData(null, Alice, 0, 0, PipeServerVerdict.Unknown)]
    [InlineData(Bob, null, 11, 10, PipeServerVerdict.Unknown)]
    // Another ordinary account.
    [InlineData(Bob, Alice, 11, 10, PipeServerVerdict.Foreign)]
    [InlineData(Bob, Alice, null, null, PipeServerVerdict.Foreign)]
    public void Only_a_pipe_of_another_account_is_refused(string? owner, string? me, int? server, int? service, object expected) =>
        Assert.Equal(expected, PipeServerIdentity.Evaluate(owner is null ? null : new SecurityIdentifier(owner), me is null ? null : new SecurityIdentifier(me), server, service).Verdict);

    [Fact]
    public async Task A_service_run_by_the_same_user_is_accepted()
    {
        await using var server = new PipeServer(_log, _name, new PipeServerLimits());
        server.Start();
        await using var pipe = await Connect(hello: false);
        Assert.Equal(PipeServerVerdict.Trusted, PipeServerIdentity.CheckServer(pipe).Verdict);
        Assert.Null(PipeServerIdentity.ServiceProcessId("NoSuchService-" + _name));
        Assert.True(PipeServerIdentity.ServiceProcessId("EventLog") > 0);
    }

    [Theory]
    [InlineData((int)PipeServerVerdict.Foreign, false)]
    [InlineData((int)PipeServerVerdict.Unknown, true)]
    [InlineData((int)PipeServerVerdict.Trusted, true)]
    [InlineData(-1, true)]   // the check itself fails
    public async Task A_refused_server_gets_no_message_and_anything_else_is_connected(int verdict, bool connects)
    {
        await using var server = new PipeServer(_log, _name, new PipeServerLimits());
        server.Start();
        var checks = 0;
        await using var client = new PipeClient(_log, _name, _ =>
        {
            Interlocked.Increment(ref checks);
            return verdict < 0 ? throw new InvalidOperationException("x") : new PipeServerIdentity.Check((PipeServerVerdict)verdict, "test");
        }) { HelloFactory = () => new HelloMessage() };
        var changes = 0;
        client.ConnectionChanged += _ => Interlocked.Increment(ref changes);
        client.Start();
        await Until(() => Volatile.Read(ref checks) > 0, "the check");
        if (connects)
        {
            await Until(() => server.Clients.Count == 1 && client.IsConnected, "the connection");
            return;
        }
        await Task.Delay(500);
        Assert.False(client.IsConnected);
        Assert.Empty(server.Clients);
        Assert.Equal(0, changes);
        Assert.Contains(_log.Lines, l => l.Level == LogLevel.Error && l.Text.StartsWith("Not connecting", StringComparison.Ordinal));
    }
}

internal static class BoundedLineReaderTestExtensions
{
    public static async Task Drain(this BoundedLineReader reader) { while (await reader.ReadLineAsync(default) is not null) { } }
}
