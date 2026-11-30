using System.Text;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Ipc;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Native;
using Arkimentum.AppMonitor.Prerequisites;
using Arkimentum.AppMonitor.Providers;
using Arkimentum.AppMonitor.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// The install failures devices reported 2026-11-12..30, recognised from the very texts they sent: network errors on
/// H-PARALLELSVM (a VM that sleeps and loses its network), Git for Windows refusing to run beside orphaned Git Bash tools on
/// CPC-hsk-HSNE00X, and Windows ADK's failing uninstaller on H-PARALLELSVM.
/// </summary>
public class InstallFailureClassificationTests
{
    /// <summary>winget's last output lines as the event carried them (" | " joins lines), back as output.</summary>
    private static string Lines(string joined) => joined.Replace(" | ", "\r\n") + "\r\n";

    private static int Hex(uint code) => unchecked((int)code);

    // ---------------------------------------------------------------- network (H-PARALLELSVM)

    public static TheoryData<uint, string, uint> NetworkFailures => new()
    {
        // Chrome 2026-11-18 05:43:32 (the event recorded twice), and 08:20 / 07:04
        { 0x80072EE7, "Downloading https://dl.google.com/release2/chrome/achmvkoodhx6n2pbdfwya7pv55qa_158.0.8127.37/158.0.8127.37_chrome_installer_uncompressed.exe | An unexpected error occurred while executing the command: | InternetOpenUrl() failed. | 0x80072ee7 : The server name or address could not be resolved", 0x80072EE7 },
        // Acrobat Reader 2026-11-19 03:01
        { 0x80072EFD, "Downloading https://ardownload3.adobe.com/pub/adobe/reader/win/AcrobatDC/2600322110/AcroRdrDC2600322110_MUI.exe | An unexpected error occurred while executing the command: | InternetOpenUrl() failed. | 0x80072efd : A connection with the server could not be established", 0x80072EFD },
        // Firefox 2026-11-19 08:48
        { 0x80072EFF, "Downloading https://download-installer.cdn.mozilla.net/pub/firefox/releases/160.0.1/win64-aarch64/en-US/Firefox%20Setup%20160.0.1.exe | An unexpected error occurred while executing the command: | InternetReadFile() failed. | 0x80072eff : The connection with the server was reset", 0x80072EFF },
        // Claude 2026-11-21 06:01
        { 0x80072EFE, "Downloading https://downloads.claude.ai/releases/win32/arm64/6.28899.2/Claude-155ca43c0ad5a4bd5734795688543b65b464cf47.msix | An unexpected error occurred while executing the command: | InternetReadFile() failed. | 0x80072efe : The connection with the server was terminated abnormally", 0x80072EFE },
        // Claude 2026-11-21 06:47
        { 0x80072EFD, "An unexpected error occurred while executing the command: | InternetOpenUrl() failed. | 0x80072efd : A connection with the server could not be established", 0x80072EFD },
        // Claude 2026-11-21 07:08: the MSIX deployment's own code, as "Installer failed with exit code"
        { 0x80072EFF, "Microsoft is not responsible for, nor does it grant any licenses to, third-party packages. | Successfully verified installer hash | Starting package install... | Installer failed with exit code: 0x80072eff : The connection with the server was reset", 0x80072EFF },
        // Git 2026-11-20 19:09
        { 0x80072F19, "Downloading https://github.com/git-for-windows/git/releases/download/v2.56.1.windows.1/Git-2.56.1-arm64.exe | An unexpected error occurred while executing the command: | InternetOpenUrl() failed. | 0x80072f19 : It was not possible to connect to the revocation server or a definitive response could not be obtained.", 0x80072F19 },
        // The installer's code in the output, winget's own a generic "installer failed"
        { 0x8A150006, "Starting package install... | Installer failed with exit code: 0x80072eff : The connection with the server was reset", 0x80072EFF },
    };

    [Theory]
    [MemberData(nameof(NetworkFailures))]
    public void The_devices_network_failures_are_recognised(uint exitCode, string output, uint expected)
    {
        Assert.Equal(Hex(expected), InstallFailureClassifier.NetworkErrorCode(Hex(exitCode), Lines(output)));

        var result = WingetProvider.InterpretWingetExitCode(Hex(exitCode), new ProcessRunResult(Hex(exitCode), Lines(output), string.Empty));
        Assert.False(result.Success);
        Assert.True(result.NetworkUnavailable);
        Assert.False(result.InstallerBusy);
        Assert.False(result.PreviousUninstallFailed);
        Assert.Contains("network was unavailable", result.Message);
        Assert.Contains($"0x{expected:X8}", result.Message);
    }

    [Theory]
    [InlineData(0x80072EE2u, "")]  // timeout
    [InlineData(0x8007274Cu, "")]  // WSAETIMEDOUT
    [InlineData(0x80D02002u, "")]  // Delivery Optimization: no progress
    public void Other_connectivity_codes_count_as_network_too(uint exitCode, string output)
    {
        Assert.True(InstallFailureClassifier.IsNetworkFailure(Hex(exitCode), output));
    }

    [Theory]
    [InlineData(0x8A150006u, "Successfully verified installer hash | Starting package install... | Installer failed with exit code: 1 | Installer log is available at: C:\\ProgramData\\Arkimentum\\AppMonitor\\Logs\\Installers\\git_Git.Git_20261125-114436.log")]
    [InlineData(0x8A150030u, "Successfully verified installer hash | Starting package uninstall... | Uninstall failed with exit code: 2148077575")]
    [InlineData(0x8A15008Eu, "A newer version was found, but the install technology is different from the current version installed. Please uninstall the package and install the newer version.")]
    [InlineData(0x80072F0Du, "0x80072f0d : The certificate authority is invalid or incorrect")] // a certificate error does not pass by waiting
    [InlineData(0x80190194u, "Download request status is not success. | 0x80190194 : Not found (404).")]
    [InlineData(0u, "0x80072ee7 : The server name or address could not be resolved")]
    public void Other_failures_are_not_network(uint exitCode, string output)
    {
        Assert.False(InstallFailureClassifier.IsNetworkFailure(Hex(exitCode), Lines(output)));
        Assert.False(WingetProvider.InterpretWingetExitCode(Hex(exitCode), new ProcessRunResult(Hex(exitCode), Lines(output), string.Empty)).NetworkUnavailable);
    }

    [Fact]
    public void The_services_install_for_all_users_keeps_the_network_flag()
    {
        var output = Lines("An unexpected error occurred while executing the command: | InternetOpenUrl() failed. | 0x80072ee7 : The server name or address could not be resolved");
        var result = WingetProvider.InterpretAllUsersInstallExit(Hex(0x80072EE7), new ProcessRunResult(Hex(0x80072EE7), output, string.Empty));

        Assert.True(result.NetworkUnavailable);
    }

    // ---------------------------------------------------------------- Windows ADK: the previous version's uninstaller

    private const string AdkOutput =
        "Microsoft is not responsible for, nor does it grant any licenses to, third-party packages. | Successfully verified installer hash | Starting package uninstall... | Uninstall failed with exit code: 2148077575";

    [Fact]
    public void The_adk_failure_is_the_previous_versions_uninstaller()
    {
        var exit = Hex(0x8A150030);
        Assert.True(InstallFailureClassifier.IsPreviousUninstallFailure(exit, Lines(AdkOutput)));
        Assert.Equal(2148077575L, InstallFailureClassifier.UninstallerExitCode(Lines(AdkOutput)));
        Assert.Equal("0x80091007", InstallFailureClassifier.FormatExitCode(2148077575L));
        Assert.Equal("0x80091007", InstallFailureClassifier.FormatExitCode(unchecked((int)0x80091007)));
        Assert.Equal("3", InstallFailureClassifier.FormatExitCode(3));

        var result = WingetProvider.InterpretWingetExitCode(exit, new ProcessRunResult(exit, Lines(AdkOutput), string.Empty));
        Assert.False(result.Success);
        Assert.True(result.PreviousUninstallFailed);
        Assert.False(result.NetworkUnavailable);
        Assert.Contains("0x80091007", result.Message);
    }

    [Fact]
    public void The_adk_reason_says_what_to_do()
    {
        var exit = Hex(0x8A150030);
        var plain = WingetProvider.InterpretWingetExitCode(exit, new ProcessRunResult(exit, Lines(AdkOutput), string.Empty));

        var result = WingetProvider.WithPreviousUninstallReason(plain, "Windows Assessment and Deployment Kit", "10.1.28000.1", "Microsoft.WindowsADK", Lines(AdkOutput));

        Assert.True(result.PreviousUninstallFailed);
        Assert.StartsWith("The uninstaller of the installed 10.1.28000.1 of Windows Assessment and Deployment Kit fails (exit 0x80091007)", result.Message);
        Assert.Contains("Repair or uninstall", result.Message);
        Assert.Contains("Update button", result.Message);
        Assert.Contains("0x8A150030", result.Message);
    }

    [Theory]
    [InlineData(0u, "Uninstall failed with exit code: 5")]
    [InlineData(0x8A150006u, "Installer failed with exit code: 1")]
    public void Other_results_are_not_an_uninstaller_failure(uint exitCode, string output)
    {
        Assert.False(InstallFailureClassifier.IsPreviousUninstallFailure(Hex(exitCode), output));
    }

    // ---------------------------------------------------------------- Git: processes holding the installer

    /// <summary>The end of git_Git.Git_20261125-114436.log (Inno Setup 7.1.0, UTF-8 with BOM); all five failures named the same pids.</summary>
    private const string GitLogTail =
        "2026-11-25 11:44:37.857   Successfully imported the DLL function. Delay loaded? No\r\n" +
        "2026-11-25 11:44:39.356   Defaulting to Cancel for suppressed message box (Retry/Cancel):\r\n" +
        "                          The following process(es) use Git for Windows:\r\n" +
        "                          \r\n" +
        "                          grep (PID 22352)\r\n" +
        "                          cut (PID 26720)\r\n" +
        "                          tail (PID 14748)\r\n" +
        "                          \r\n" +
        "                          Please terminate those processes and retry.\r\n" +
        "                          Alternatively, cancel to abandon setup altogether.\r\n" +
        "2026-11-25 11:44:39.356   Failed to proceed to next wizard page; aborting.\r\n" +
        "2026-11-25 11:44:39.356   Caught EAbort exception.\r\n" +
        "2026-11-25 11:44:39.356   Deinitializing Setup.\r\n" +
        "2026-11-25 11:44:39.357   Log closed.\r\n";

    private const string GitOutput =
        "Successfully verified installer hash | Starting package install... | Installer failed with exit code: 1 | Installer log is available at: C:\\ProgramData\\Arkimentum\\AppMonitor\\Logs\\Installers\\git_Git.Git_20261125-114436.log";

    [Fact]
    public void The_git_installers_refusal_names_its_holders()
    {
        var holders = InstallFailureClassifier.ParseProcessesInUse(GitLogTail);

        Assert.Equal(new (string, int)[] { ("grep", 22352), ("cut", 26720), ("tail", 14748) }, holders);
    }

    [Fact]
    public void A_refusal_on_one_line_is_read_too()
    {
        var holders = InstallFailureClassifier.ParseProcessesInUse(
            "Defaulting to Cancel for suppressed message box (Retry/Cancel): The following process(es) use Git for Windows: grep (PID 22352) cut (PID 26720) tail (PID 14748) Please terminate those processes and retry.");

        Assert.Equal(["grep", "cut", "tail"], holders.Select(h => h.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Installer failed with exit code: 1")]
    [InlineData("The following process(es) use Git for Windows:\r\n\r\nexplorer (PID 4242)\r\n\r\nPlease terminate those processes and retry.")]
    public void Nothing_or_only_the_shell_is_no_holder(string text)
    {
        Assert.Empty(InstallFailureClassifier.ParseProcessesInUse(text));
    }

    [Fact]
    public void The_failure_lists_the_holders_and_only_running_user_session_executables_are_kept()
    {
        var plain = WingetProvider.InterpretWingetExitCode(Hex(0x8A150006), new ProcessRunResult(Hex(0x8A150006), Lines(GitOutput), string.Empty));
        Assert.False(plain.NetworkUnavailable);
        Assert.False(plain.PreviousUninstallFailed);

        (string, int)? ImageOf(int pid, string name) => pid switch
        {
            22352 => (@"C:\Program Files\Git\usr\bin\grep.exe", 4),
            26720 => (@"C:\Program Files\Git\usr\bin\cut.exe", 0), // session 0: never anyone's to close
            _ => null,                                                // tail: already gone
        };
        var result = WingetProvider.WithProcessesInUse(plain, "Git", Lines(GitOutput) + GitLogTail, ImageOf);

        Assert.False(result.Success);
        Assert.Equal(["grep", "cut", "tail"], result.ProcessesInUse!);
        Assert.Equal([@"C:\Program Files\Git\usr\bin\grep.exe"], result.ProcessesInUsePaths!);
        Assert.Equal("The installer of Git stopped because grep, cut and tail were running and using its files (installer exit 1); nothing was installed. " +
                     "Not counted as a failure: they are asked to be closed before the next attempt.", result.Message);
    }

    [Fact]
    public void A_failure_without_holders_is_unchanged()
    {
        var plain = InstallResult.Fail("winget upgrade failed with exit code -1978335226 (0x8A150006).", Hex(0x8A150006));

        Assert.Same(plain, WingetProvider.WithProcessesInUse(plain, "Git", "Installer failed with exit code: 1", (_, _) => null));
    }

    [Theory]
    [InlineData("utf-8-bom")]
    [InlineData("utf-16le")]
    [InlineData("utf-8")]
    public void The_log_tail_is_read_in_its_own_encoding(string encoding)
    {
        var path = Path.Combine(Path.GetTempPath(), $"appmon-log-{Guid.NewGuid():N}.log");
        try
        {
            var bytes = encoding switch
            {
                "utf-8-bom" => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(GitLogTail)],
                "utf-16le" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(GitLogTail)],
                _ => Encoding.UTF8.GetBytes(GitLogTail),
            };
            File.WriteAllBytes(path, bytes);

            var text = InstallFailureClassifier.ReadLogTail(path);

            Assert.Equal(3, InstallFailureClassifier.ParseProcessesInUse(text).Count);
            Assert.DoesNotContain('\0', text!);
            // Only the end is read, and a cut in UTF-16 still starts on a character.
            var tail = InstallFailureClassifier.ReadLogTail(path, 200);
            Assert.NotNull(tail);
            Assert.EndsWith("Log closed.\r\n", tail);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_missing_log_reads_as_nothing()
    {
        Assert.Null(InstallFailureClassifier.ReadLogTail(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.log")));
        Assert.Null(InstallFailureClassifier.ReadLogTail(null));
    }

    // ---------------------------------------------------------------- end to end through the provider

    private static readonly AppPolicy GitPolicy = new() { AppId = "git", DisplayName = "Git", WingetId = "Git.Git", ProcessNames = ["git-bash", "git", "bash"] };

    private static PendingUpdate GitPending() => new()
    {
        AppId = "git",
        DisplayName = "Git",
        InstalledVersion = "2.56.0.4",
        AvailableVersion = "2.56.1",
        Source = UpdateSource.Winget,
        Context = InstallContext.System,
        WingetId = "Git.Git",
        WingetIdAlternatives = "Git.Git",
    };

    /// <summary>Stands in for winget: the upgrade answers as on the device (and writes the installer log it is given); the listing keeps 2.56.0.4.</summary>
    private sealed class FakeWinget(int upgradeExit, string upgradeOutput, string? installerLog = null)
    {
        public List<string> Calls { get; } = [];

        public Task<ProcessRunResult> Run(string args, TimeSpan timeout, ExecutionContextInfo context, CancellationToken ct)
        {
            lock (Calls) Calls.Add(args);
            if (args.StartsWith("upgrade --id ", StringComparison.Ordinal))
            {
                var log = args.IndexOf(" --log ", StringComparison.Ordinal);
                if (installerLog is not null && log >= 0)
                {
                    var rest = args[(log + " --log ".Length)..].TrimStart('"');
                    var end = rest.IndexOfAny(['"', ' ']);
                    var path = end < 0 ? rest : rest[..end];
                    File.WriteAllText(path, installerLog, new UTF8Encoding(true));
                }
                return Task.FromResult(new ProcessRunResult(upgradeExit, upgradeOutput, string.Empty));
            }
            if (args.StartsWith("list --id Git.Git ", StringComparison.Ordinal))
                return Task.FromResult(new ProcessRunResult(0, "Name Id      Version  Source\r\n-----------------------------\r\nGit  Git.Git 2.56.0.4 winget\r\n", string.Empty));
            return Task.FromResult(new ProcessRunResult(1, string.Empty, string.Empty));
        }
    }

    [Fact]
    public async Task The_git_refusal_comes_out_of_the_provider_with_its_holders()
    {
        var logs = Path.Combine(Path.GetTempPath(), $"appmon-installers-{Guid.NewGuid():N}");
        try
        {
            var winget = new FakeWinget(Hex(0x8A150006), Lines(GitOutput), GitLogTail);
            var provider = new WingetProvider(NullLogger<WingetProvider>.Instance, new ProviderOptions { InstallerLogDirectory = logs })
            { LookupRunner = winget.Run, InstallRunner = winget.Run };

            var result = await provider.InstallAsync(GitPolicy, GitPending(), ExecutionContextInfo.System, null, CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(["grep", "cut", "tail"], result.ProcessesInUse!);
            // pids 22352/26720/14748 are not grep, cut and tail on this machine
            Assert.Empty(result.ProcessesInUsePaths!);
            Assert.Contains("grep, cut and tail were running", result.Message);
            Assert.Single(winget.Calls, c => c.StartsWith("upgrade ", StringComparison.Ordinal));
        }
        finally { if (Directory.Exists(logs)) Directory.Delete(logs, recursive: true); }
    }

    [Fact]
    public async Task A_network_failure_is_final_no_other_id_and_no_fallback()
    {
        var output = Lines("Downloading https://github.com/git-for-windows/git/releases/download/v2.56.1.windows.1/Git-2.56.1-arm64.exe | An unexpected error occurred while executing the command: | InternetOpenUrl() failed. | 0x80072ee7 : The server name or address could not be resolved");
        var winget = new FakeWinget(Hex(0x80072EE7), output);
        var provider = new WingetProvider(NullLogger<WingetProvider>.Instance, new ProviderOptions()) { LookupRunner = winget.Run, InstallRunner = winget.Run };

        var result = await provider.InstallAsync(GitPolicy with { WingetId = "Git.Git;Git.Git.Other" }, GitPending(), ExecutionContextInfo.System, null, CancellationToken.None);

        Assert.True(result.NetworkUnavailable);
        Assert.Single(winget.Calls, c => c.StartsWith("upgrade ", StringComparison.Ordinal));
        Assert.DoesNotContain(winget.Calls, c => c.StartsWith("install ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_adk_failure_comes_out_of_the_provider_with_its_reason()
    {
        var winget = new FakeWinget(Hex(0x8A150030), Lines(AdkOutput));
        var provider = new WingetProvider(NullLogger<WingetProvider>.Instance, new ProviderOptions()) { LookupRunner = winget.Run, InstallRunner = winget.Run };

        var result = await provider.InstallAsync(GitPolicy, GitPending(), ExecutionContextInfo.System, null, CancellationToken.None);

        Assert.True(result.PreviousUninstallFailed);
        Assert.Contains("uninstaller of the installed 2.56.0.4 of Git fails (exit 0x80091007)", result.Message);
    }

    // ---------------------------------------------------------------- on the pipe

    [Fact]
    public void The_tray_reports_the_classification_to_the_service()
    {
        var message = new UserInstallResultMessage
        {
            UpdateKey = "k",
            Result = InstallResult.Fail("x", 1) with
            {
                NetworkUnavailable = true,
                PreviousUninstallFailed = true,
                ProcessesInUse = ["grep"],
                ProcessesInUsePaths = [@"C:\Program Files\Git\usr\bin\grep.exe"],
            },
        };

        var back = Assert.IsType<UserInstallResultMessage>(IpcJson.Deserialize(IpcJson.Serialize(message))).Result;

        Assert.True(back.NetworkUnavailable);
        Assert.True(back.PreviousUninstallFailed);
        Assert.Equal(["grep"], back.ProcessesInUse!);
        Assert.Equal([@"C:\Program Files\Git\usr\bin\grep.exe"], back.ProcessesInUsePaths!);
    }

    [Fact]
    public void An_older_trays_result_has_no_classification()
    {
        const string line = "{\"$type\":\"userInstallResult\",\"updateKey\":\"k\",\"result\":{\"success\":false,\"exitCode\":1603,\"message\":\"x\"}}";

        var back = Assert.IsType<UserInstallResultMessage>(IpcJson.Deserialize(line)).Result;

        Assert.False(back.NetworkUnavailable);
        Assert.False(back.PreviousUninstallFailed);
        Assert.Null(back.ProcessesInUse);
    }

    [Fact]
    public void The_tray_sees_the_holds()
    {
        var at = new DateTimeOffset(2026, 11, 20, 20, 0, 0, TimeSpan.Zero);
        var message = new StateMessage
        {
            Updates = [new PendingUpdate
            {
                AppId = "git", NetworkRetryUtc = at, InUseRetryUtc = at, InUseProcessPaths = [@"C:\Program Files\Git\usr\bin\grep.exe"],
                UninstallFailedVersion = "2.56.0.4", InstalledVersion = "2.56.0.4",
            }],
        };

        var back = Assert.IsType<StateMessage>(IpcJson.Deserialize(IpcJson.Serialize(message))).Updates.Single();

        Assert.Equal(at, back.NetworkRetryUtc);
        Assert.Equal(at, back.InUseRetryUtc);
        Assert.Single(back.InUseProcessPaths);
        Assert.True(back.NeedsManualUninstall());
    }

    [Fact]
    public void Classification_is_carried_into_a_wrapped_failure()
    {
        var inner = InstallResult.Fail("inner", 5) with { NetworkUnavailable = true, ProcessesInUse = ["a"] };

        var outer = InstallResult.Fail("outer", 6).WithClassificationOf(inner);

        Assert.Equal("outer", outer.Message);
        Assert.True(outer.NetworkUnavailable);
        Assert.Equal(["a"], outer.ProcessesInUse!);
    }

    // ---------------------------------------------------------------- the prerequisite event (H-PARALLELSVM 2026-11-17)

    [Fact]
    public void A_failed_repair_event_never_ends_in_a_dangling_dash()
    {
        Assert.Equal("Repair failed: winget 1.30.300 available", UpdateCoordinator.PrerequisiteEventText("Repair failed", "winget 1.30.300 available", ""));
        Assert.Equal("Repair failed: winget 1.30.300 available", UpdateCoordinator.PrerequisiteEventText("Repair failed", "winget 1.30.300 available", "  "));
        Assert.Equal("Repair failed: winget is not available - timeout", UpdateCoordinator.PrerequisiteEventText("Repair failed", "winget is not available", "timeout"));
    }

    [Fact]
    public void A_failed_repair_always_has_a_reason()
    {
        Assert.Equal("boom", PrerequisiteManager.RepairFailureReason(new ProcessRunResult(1, "FAILED=boom", ""), "boom"));
        Assert.Equal("exit 1: Trying Microsoft.WinGet.Client | Module repair failed: no network | FAILED=",
            PrerequisiteManager.RepairFailureReason(new ProcessRunResult(1, "Trying Microsoft.WinGet.Client\nModule repair failed: no network\nFAILED=", ""), ""));
        Assert.Equal("the repair script exited with 1 and no output", PrerequisiteManager.RepairFailureReason(new ProcessRunResult(1, "", ""), null));
        Assert.StartsWith("the repair script could not be started", PrerequisiteManager.RepairFailureReason(new ProcessRunResult(-1, "", "", StartFailure: "not found"), null));
    }
}
