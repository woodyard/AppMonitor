using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Principal;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Inventory;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Prerequisites;
using Arkimentum.AppMonitor.Service;
using Arkimentum.AppMonitor.Service.State;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// The real coordinator on a pipe of its own, with one per-user update of the user who runs the tests, and tray agents
/// played by the test at the other end. Nothing is ever installed: the agent is only told to, and the test answers.
/// </summary>
internal sealed class UserInstallHarness : IAsyncDisposable
{
    private static readonly string Sid = WindowsIdentity.GetCurrent().User!.Value;

    private readonly string _dir = Directory.CreateTempSubdirectory("appmon-user-").FullName;
    private readonly string _pipeName = "appmon-test-" + Guid.NewGuid().ToString("N");
    private readonly AgentSettings _settings;
    private readonly StateStore _store = new(NullLogger<StateStore>.Instance);
    private readonly PipeServer _pipe;
    private readonly List<FakeTray> _trays = [];

    public UserInstallHarness(Action<PendingUpdate>? configure = null)
    {
        var u = new PendingUpdate
        {
            AppId = "app", DisplayName = "App", Context = InstallContext.User, UserSid = Sid, Source = UpdateSource.Web, InstalledVersion = "1.0", AvailableVersion = "2.0",
            State = UpdateState.Scheduled, InstallRequested = true, FirstDetectedUtc = DateTimeOffset.UtcNow.AddDays(-3),
        };
        configure?.Invoke(u);
        Key = u.Key;
        // The rest of the policy comes from the update, so that a scan copies the same back.
        var policy = new AppPolicy
        {
            AppId = "app", DisplayName = "App", Source = UpdateSource.Web, Context = InstallContext.User,
            ProcessNames = [.. u.ProcessNames], Mandatory = u.Mandatory, DeadlineHours = 1, ForceCloseAtDeadline = u.ForceCloseAtDeadline, CloseGracePeriodMinutes = u.CloseGracePeriodMinutes, AutoInstall = u.AutoInstall,
        };
        _settings = new AgentSettings { StateDirectory = _dir, Apps = [policy] };
        var state = new ServiceState { LastScanUtc = DateTimeOffset.UtcNow };
        state.Updates[u.Key] = u;
        _store.Save(_settings, state);

        var reader = new RegistryConfigurationReader(NullLogger<RegistryConfigurationReader>.Instance, catalog: null, Microsoft.Win32.Registry.CurrentUser);
        var provider = new SettingsProvider(reader, NullLogger<SettingsProvider>.Instance) { Overrides = _ => _settings };
        _pipe = new PipeServer(NullLogger<PipeServer>.Instance, _pipeName);
        Coordinator = new UpdateCoordinator(new ErrorLog(Errors), NullLoggerFactory.Instance, provider, _store, _pipe,
            new InstalledAppScanner(NullLogger<InstalledAppScanner>.Instance), new TrayLauncher(NullLogger<TrayLauncher>.Instance, _pipe),
            new PrerequisiteManager(NullLogger<PrerequisiteManager>.Instance))
        {
            WindowsInstallerBusy = () => false, WindowsInstallerDelay = (_, _) => Task.CompletedTask, Clock = () => DateTimeOffset.UtcNow + Ahead,
        };
        Coordinator.LoadStateForCli();
        Coordinator.AgentUpdateCheckSettled();
        _pipe.Start();
    }

    public UpdateCoordinator Coordinator { get; }
    /// <summary>What the coordinator logged as an error: an exception in an install turn ends up nowhere else.</summary>
    public ConcurrentQueue<string> Errors { get; } = new();
    public string Key { get; }
    /// <summary>How far the service's clock is ahead of the real one: what the device has slept, as far as the service can tell.</summary>
    public TimeSpan Ahead { get; set; }
    public PendingUpdate? Update => Coordinator.TrackedUpdates().SingleOrDefault();
    /// <summary>The history as it was saved last.</summary>
    public IReadOnlyList<InstallHistoryEntry> History => _store.Load(_settings, readOnly: true).InstallHistory;
    public Task TickAsync() => Coordinator.EvaluatePoliciesAsync(CancellationToken.None);

    /// <summary>Runs a scan that the agents answer (<see cref="FakeTray.Scan"/>).</summary>
    public async Task ScanAsync()
    {
        if (!await Coordinator.RunScanAsync("test", CancellationToken.None)) throw new InvalidOperationException("The scan did not run");
    }

    /// <summary>Generous, for a build agent with two processors.</summary>
    public static async Task Until(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("Timed out waiting: " + what);
            await Task.Delay(20);
        }
    }

    public async Task<FakeTray> ConnectAsync()
    {
        var tray = new FakeTray(_pipeName, Key);
        _trays.Add(tray);
        await Until(() => tray.Received.Any(m => m is StateMessage), "the agent's first state");
        return tray;
    }

    /// <summary>Connects an agent and lets the policy start the update's install in it.</summary>
    public async Task<(FakeTray Tray, RunUserInstallMessage Request)> StartInstallAsync()
    {
        var tray = await ConnectAsync();
        await TickAsync();
        return (tray, await tray.NextAsync<RunUserInstallMessage>());
    }

    public async Task DisconnectAsync(FakeTray tray)
    {
        await tray.DisposeAsync();
        await Until(() => !_pipe.Clients.Any(), "the service to see the agent go");
        await Until(() => Update?.State != UpdateState.Installing && !Coordinator.InstallTurnsPending, "the attempt to end");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var tray in _trays) await tray.DisposeAsync();
        // An install left open ends with its agent, and still writes the state.
        await Until(() => !_pipe.Clients.Any() && !Coordinator.InstallTurnsPending, "the last turn to end");
        await Coordinator.DisposeAsync();
        await _pipe.DisposeAsync();
        // The policy is evaluated once more after the last turn, by itself, and may be writing the state right now.
        for (var attempt = 1; ; attempt++)
        {
            try { Directory.Delete(_dir, recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception ex) when (attempt < 100 && ex is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
        }
    }

    private sealed class ErrorLog(ConcurrentQueue<string> errors) : ILogger<UpdateCoordinator>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Error;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) errors.Enqueue($"{formatter(state, exception)} {exception}");
        }
    }

    /// <summary>A tray agent as the service sees it. It answers scans and close requests by itself, installs only as the test says.</summary>
    internal sealed class FakeTray : IAsyncDisposable
    {
        private readonly PipeClient _client;
        private readonly string _key;
        private int _next;

        public FakeTray(string pipeName, string key)
        {
            _key = key;
            _client = new PipeClient(NullLogger.Instance, pipeName, _ => new PipeServerIdentity.Check(PipeServerVerdict.Trusted, "test"))
            {
                HelloFactory = () => new HelloMessage { AgentVersion = "test" },
            };
            _client.MessageReceived += message =>
            {
                Received.Enqueue(message);
                if (message is RunUserScanMessage scan)
                    _ = _client.SendAsync(new UserScanResultMessage { ScanId = scan.ScanId, Results = [Scan] });
                if (message is CloseProcessesMessage close) _ = Task.Run(async () =>
                {
                    if (WhileClosing is { } meanwhile) await meanwhile();
                    await _client.SendAsync(new ProcessesClosedMessage { UpdateKey = close.UpdateKey });
                });
            };
            _client.Start();
        }

        public ConcurrentQueue<IpcMessage> Received { get; } = new();

        /// <summary>What happens between the service's order to close the application and the answer to it.</summary>
        public Func<Task>? WhileClosing { get; set; }

        /// <summary>What this user's next scan finds.</summary>
        public UpdateCheckResult Scan { get; set; } = Offers("1.0", "2.0");

        public static UpdateCheckResult Offers(string installed, string available) =>
            new() { AppId = "app", Source = UpdateSource.Web, IsInstalled = true, UpdateAvailable = true, InstalledVersion = installed, AvailableVersion = available };
        public static UpdateCheckResult UpToDate(string installed) => new() { AppId = "app", Source = UpdateSource.Web, IsInstalled = true, InstalledVersion = installed };
        public static UpdateCheckResult Missing => new() { AppId = "app", Source = UpdateSource.Web };

        /// <summary>The next message of this type not returned before.</summary>
        public async Task<T> NextAsync<T>() where T : IpcMessage
        {
            T? found = null;
            await Until(() =>
            {
                var all = Received.ToArray();
                for (; found is null && _next < all.Length; _next++) found = all[_next] as T;
                return found is not null;
            }, typeof(T).Name);
            return found!;
        }

        public Task SendAsync(IpcMessage message) => _client.SendAsync(message);

        public Task AnswerAsync(string? requestId, InstallResult result) => SendAsync(new UserInstallResultMessage { UpdateKey = _key, RequestId = requestId, Result = result });

        /// <summary>Returns once the service has taken in everything sent before.</summary>
        public async Task SettleAsync()
        {
            var request = new RequestScanMessage();
            await SendAsync(request);
            await Until(() => Received.Any(m => m is AckMessage a && a.InReplyTo == request.MessageId), "the acknowledgement");
        }

        public ValueTask DisposeAsync() => _client.DisposeAsync();
    }
}
