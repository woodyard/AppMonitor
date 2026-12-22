using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Logging;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Tray.Infrastructure;
using Arkimentum.AppMonitor.Tray.Services;
using Arkimentum.AppMonitor.Tray.ViewModels;
using Arkimentum.AppMonitor.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkimentum.AppMonitor.Tray;

/// <summary>
/// Composition root. One agent per interactive session; it lives in the tray until the session ends and is
/// driven entirely by the service over the named pipe.
/// </summary>
public partial class App : Application
{
    private IHost? _host;
    private SingleInstance? _instance;
    private ILogger<App>? _log;
    private CommandLineOptions _options = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Merges the brand palette over the Fluent theme and keeps following the system light/dark setting.
        BrandTheme.Initialize();

        _options = CommandLineOptions.Parse(e.Args);
        AppInfo.EnsureDirectories();

        // Must happen before any window exists: it is what the notification platform and the taskbar identify us by.
        ToastRegistration.SetProcessAumid(AgentSettings.ToastAppUserModelId);

        _instance = new SingleInstance();
        if (!_instance.TryAcquire())
        {
            // Another agent already owns this session: hand it the command line (it comes forward only for --show) and leave.
            SingleInstance.SignalPrimary(e.Args);
            _instance.Dispose();
            _instance = null;
            Shutdown();
            return;
        }
        _instance.Activated += OnSecondInstance;
        _instance.StartListening();

        HookExceptionHandlers();

        var settings = ReadRegistrySettings();
        _host = BuildHost(settings);
        _log = _host.Services.GetRequiredService<ILogger<App>>();
        try { _host.Start(); }
        catch (Exception ex)
        {
            // Leave rather than linger: the dispatcher handler below would swallow this, and a process with no host, no
            // icon and no pipe connection kept the service from starting a working agent in this session (it starts
            // one only where no tray process runs). Exiting lets it start a fresh one within a couple of minutes.
            _log.LogCritical(ex, "The tray agent could not start; exiting so the service can start it again");
            _host.Dispose();
            _host = null;
            Shutdown(1);
            return;
        }

        _log.LogInformation(
            "{Product} tray agent {Version} started in session {Session} for {User} (show={Show}, minimized={Minimized}, debug={Debug}, toastActivated={Toast})",
            AgentSettings.ProductName, AppInfo.Version, AppInfo.SessionId, AppInfo.UserName,
            _options.Show, _options.Minimized, _options.Debug, _options.ToastActivated);

        if (_options.Show) _host.Services.GetRequiredService<IWindowService>().ShowMain();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _log?.LogInformation("Tray agent exiting with code {Code}", e.ApplicationExitCode);
        // Only the agent of this session; a second start that handed over its command line has nothing to stop.
        if (_instance is not null) StartExitWatchdog();

        if (_host is { } host)
        {
            // What belongs to this thread goes first, here: the host stops on other threads while this one waits.
            TearDownUi(host.Services);
            var stopped = BoundedStop.Run(async () =>
            {
                try { await host.StopAsync(HostStopTimeout).ConfigureAwait(false); }
                finally { host.Dispose(); }
            }, StopLimit, out var error);
            if (error is not null) _log?.LogWarning(error, "Shutting the host down failed");
            if (!stopped)
            {
                _log?.LogWarning("The agent did not stop within {Seconds:F0} s; ending the process", StopLimit.TotalSeconds);
                _instance?.Dispose();
                Thread.Sleep(LogWriteTime);
                Environment.Exit(e.ApplicationExitCode);
            }
        }
        _instance?.Dispose();
        base.OnExit(e);
    }

    /// <summary>What the host gives its services to stop, and what the exit gives the whole stop.</summary>
    private static readonly TimeSpan HostStopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(12);

    /// <summary>The process ends this long after the exit began, whatever still holds it.</summary>
    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(25);

    /// <summary>The log is written by a thread of its own; the last line needs a moment.</summary>
    private static readonly TimeSpan LogWriteTime = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The icon, the prompts and the timers, on the UI thread; and the cancelled installs and scans, so their winget
    /// processes have the whole stop to end in. One failure never keeps the rest from being taken down.
    /// </summary>
    private void TearDownUi(IServiceProvider services)
    {
        Try(() => services.GetRequiredService<UserContextExecutor>().CancelWork());
        Try(() => services.GetRequiredService<TrayIconService>().TearDownUi());
        Try(() => services.GetRequiredService<NotificationService>().TearDownUi());
        Try(() => services.GetRequiredService<CloseAppsCoordinator>().TearDownUi());

        void Try(Action action)
        {
            try { action(); }
            catch (Exception ex) { _log?.LogWarning(ex, "Taking down a part of the agent failed"); }
        }
    }

    /// <summary>
    /// A tray process that hangs while exiting is worse than none: it keeps the session's mutex, and the service starts no
    /// agent where one runs. So a thread of its own ends the process when the exit takes too long; it dies with the
    /// process when the exit goes as it should.
    /// </summary>
    private void StartExitWatchdog()
    {
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(ExitLimit);
            Log(null, "The agent is still running long after it began to exit; terminating the process");
            Thread.Sleep(LogWriteTime);
            // Terminates outright: Environment.Exit waits for the very things that may be stuck.
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            self.Kill();
        }) { IsBackground = true, Name = "exit-watchdog" };
        watchdog.Start();
    }

    // ---------------------------------------------------------------- composition

    private IHost BuildHost(AgentSettings settings)
    {
        var builder = Host.CreateApplicationBuilder();
        var level = _options.Debug ? LogLevel.Debug : FileLoggerExtensions.ParseLevel(settings.LogLevel);

        // The registry read above is only the starting point: once connected, the tray follows the effective LogLevel the
        // service reports (organization configuration included, see AgentStateStore.Apply). --debug pins it to Debug.
        var levelSwitch = new LogLevelSwitch(level) { Pinned = _options.Debug };
        builder.Logging.ClearProviders();
        builder.Logging.AddLevelSwitch(levelSwitch);
        builder.Logging.AddArkimentumFile(new FileLoggerOptions
        {
            Directory = AppInfo.LogDirectory,
            FilePrefix = "Arkimentum.AppMonitor.Tray",
            LevelSwitch = levelSwitch,
            RetentionDays = settings.LogRetentionDays,
            MaxFileSizeMb = settings.MaxLogFileSizeMb,
        });

        var services = builder.Services;
        services.AddSingleton(_options);
        services.AddSingleton(levelSwitch);
        services.AddSingleton(settings);
        services.AddSingleton(Dispatcher.CurrentDispatcher);
        services.AddSingleton(sp => new PipeClient(sp.GetRequiredService<ILogger<PipeClient>>()));

        services.AddSingleton<IpcClientService>();
        services.AddSingleton<AgentStateStore>();
        services.AddSingleton<IWindowService, WindowService>();
        services.AddSingleton<ToastAnswerService>();
        services.AddSingleton<CloseAppsCoordinator>();
        // The update card brings the close-apps prompt back through this narrow interface, so MainViewModel depends on
        // an ability rather than on the coordinator (which, through IWindowService, reaches MainViewModel again).
        services.AddSingleton<ICloseAppsLauncher>(sp => sp.GetRequiredService<CloseAppsCoordinator>());
        services.AddSingleton<AppIconProvider>();
        services.AddSingleton<NotificationService>();
        services.AddSingleton<UserContextExecutor>();
        services.AddSingleton<TrayIconService>();
        services.AddSingleton<AgentUpdateViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<AboutViewModel>();

        // Order matters: everything that listens must be subscribed before the pipe client starts delivering.
        services.AddHostedService(sp => sp.GetRequiredService<AgentStateStore>());
        services.AddHostedService(sp => sp.GetRequiredService<CloseAppsCoordinator>());
        // After the store and the coordinator: a kept answer is carried out against the state both have just taken in.
        services.AddHostedService(sp => sp.GetRequiredService<ToastAnswerService>());
        services.AddHostedService(sp => sp.GetRequiredService<NotificationService>());
        services.AddHostedService(sp => sp.GetRequiredService<UserContextExecutor>());
        services.AddHostedService(sp => sp.GetRequiredService<TrayIconService>());
        services.AddHostedService(sp => sp.GetRequiredService<IpcClientService>());
        services.AddHostedService<WingetUserRegistrationService>();

        return builder.Build();
    }

    /// <summary>HKLM settings, read-only, purely to pick the starting log level before the logger exists.</summary>
    private static AgentSettings ReadRegistrySettings()
    {
        try
        {
            var reader = new RegistryConfigurationReader(NullLogger<RegistryConfigurationReader>.Instance, catalog: null);
            return reader.Read();
        }
        catch
        {
            return new AgentSettings();
        }
    }

    // ---------------------------------------------------------------- second instance

    private void OnSecondInstance(string[] args)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!CommandLineOptions.OpensWindowOfRunningAgent(args))
            {
                // The logon's second start (service launcher and Run value both start the agent): nothing to show.
                _log?.LogInformation("A second instance started ({Args}) and left; this one stays in the tray", string.Join(" ", args));
                return;
            }
            _log?.LogInformation("A second instance asked this one to come forward ({Args})", string.Join(" ", args));
            _host?.Services.GetRequiredService<IWindowService>().ShowMain();
        });
    }

    // ---------------------------------------------------------------- failure handling

    private void HookExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            Log(args.Exception, "Unhandled dispatcher exception");
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log(args.ExceptionObject as Exception, "Unhandled application exception");

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };
    }

    /// <summary>Failures go to the log, never to a dialog: the agent must not interrupt the user with a crash box.</summary>
    private void Log(Exception? exception, string message)
    {
        try { _log?.LogError(exception, "{Message}", message); }
        catch { /* nothing left to do */ }
    }
}
