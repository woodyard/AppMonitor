using System.Management.Automation.Language;
using System.Security.AccessControl;
using System.Security.Principal;
using Arkimentum.AppMonitor.Admin.Infrastructure;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// Parts of the deploy scripts, run under Windows PowerShell 5.1 against temporary folders. The scripts themselves are never
/// started: the functions are taken out of them, and those that stop processes or services are replaced.
/// </summary>
public sealed class InstallerScriptTests : IDisposable
{
    private const string Install = "Install-ArkimentumAppMonitor.ps1", Uninstall = "Uninstall-ArkimentumAppMonitor.ps1";
    private static readonly string[] Relaunch = ["ConvertTo-CommandLine", "Get-ForwardedArgument", "Invoke-NativeHost"];
    private static readonly string[] Payload =
        ["Write-Info", "Copy-Payload", "Remove-PayloadFolder", "Rename-PayloadFolder", "Restore-PayloadFolder", "Test-PayloadSpace", "New-StagedPayload", "Switch-PayloadFolder"];

    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "AppMonitor Tests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Script(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Path.Combine(dir.FullName, "deploy", name) is var candidate && File.Exists(candidate)) return candidate;
        throw new FileNotFoundException(name);
    }

    private static ScriptBlockAst Parse(string name)
    {
        var ast = Parser.ParseInput(File.ReadAllText(Script(name)), out _, out var errors);
        Assert.Empty(errors);
        return ast;
    }

    private static string Functions(ScriptBlockAst script, IEnumerable<string> names) => string.Join("\r\n", names.Select(name =>
        Assert.Single(script.FindAll(a => a is FunctionDefinitionAst f && f.Name == name, false)).Extent.Text));

    private async Task<ProcessRunResult> RunAsync(string text, bool x86 = false, string arguments = "")
    {
        var file = Path.Combine(_folder, "probe script.ps1");
        await File.WriteAllTextAsync(file, text, System.Text.Encoding.Unicode);
        var system = x86 ? Environment.SpecialFolder.SystemX86 : Environment.SpecialFolder.System;
        return await ProcessRunner.RunAsync(NullLogger.Instance, Path.Combine(Environment.GetFolderPath(system), "WindowsPowerShell", "v1.0", "powershell.exe"),
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{file}\" {arguments}", TimeSpan.FromMinutes(2));
    }

    // ---------------------------------------------------------------------------------------------------- relaunch from a 32-bit host

    /// <summary>The script's own parameters and relaunch, with a body that shows what arrived in the 64-bit host.</summary>
    private static string RelaunchProbe(string name)
    {
        var script = Parse(name);
        var relaunch = Assert.Single(script.EndBlock.Statements, s => s is IfStatementAst && s.Extent.Text.Contains("Invoke-NativeHost"));
        return $$"""
            [CmdletBinding(SupportsShouldProcess = $true)]
            {{script.ParamBlock.Extent.Text}}
            Set-StrictMode -Version Latest
            $ErrorActionPreference = 'Stop'
            {{Functions(script, Relaunch)}}
            {{relaunch.Extent.Text}}
            "64-bit: $([Environment]::Is64BitProcess)"
            "folder: $((Get-Location).ProviderPath)"
            foreach ($name in ($PSBoundParameters.Keys | Sort-Object)) { "$name=[$($PSBoundParameters[$name])]" }
            exit 7
            """;
    }

    [Fact]
    public async Task Every_installer_parameter_survives_the_relaunch_from_a_32_bit_host()
    {
        var run = await RunAsync(RelaunchProbe(Install), x86: true,
            "-CloudServerUrl \"\" -CloudOrganizationId \"\" -CloudEnrollmentKey \"a \\\"b\\\" c\" -AgentUpdateFeedUrl:-odd -InstallDir \"C:\\Program Files\\App Monitor\\\\\" " +
            "-SourceRoot C:\\src\\ -LogFile .\\x.log -ScanIntervalMinutes 60 -LogLevel Debug -NoStart -Force -WhatIf");

        Assert.True(run.ExitCode == 7, run.StandardOutput + run.StandardError);
        var lines = run.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains("64-bit: True", lines);
        Assert.Equal(
            ["AgentUpdateFeedUrl=[-odd]", "CloudEnrollmentKey=[a \"b\" c]", "CloudOrganizationId=[]", "CloudServerUrl=[]", "Force=[True]", @"InstallDir=[C:\Program Files\App Monitor\]",
             "LogFile=[.\\x.log]", "LogLevel=[Debug]", "NoStart=[True]", "ScanIntervalMinutes=[60]", @"SourceRoot=[C:\src\]", "WhatIf=[True]"],
            lines.Where(l => l.Contains("=[")));
    }

    [Fact]
    public async Task Every_uninstaller_parameter_survives_the_relaunch_from_a_32_bit_host()
    {
        var run = await RunAsync(RelaunchProbe(Uninstall), x86: true, "-InstallDir \"C:\\Program Files\\App Monitor\\\\\" -RemoveData");

        Assert.True(run.ExitCode == 7, run.StandardOutput + run.StandardError);
        Assert.Contains("64-bit: True", run.StandardOutput);
        Assert.Contains(@"InstallDir=[C:\Program Files\App Monitor\]", run.StandardOutput);
        Assert.Contains("RemoveData=[True]", run.StandardOutput);
        Assert.DoesNotContain("RemoveConfiguration", run.StandardOutput);
    }

    [Fact]
    public void Both_scripts_carry_the_same_relaunch() =>
        Assert.Equal(Functions(Parse(Install), Relaunch), Functions(Parse(Uninstall), Relaunch));

    [Theory]
    [InlineData("cloud", true)]
    [InlineData("https://example.invalid/manifest.json", true)]
    [InlineData("", true)]
    [InlineData("http://example.invalid/manifest.json", false)]
    [InlineData("clouds", false)]
    public async Task The_installer_takes_https_feeds_and_the_cloud_mirror(string feed, bool accepted)
    {
        var script = Parse(Install);
        var check = Assert.Single(script.EndBlock.Statements, s => s is IfStatementAst && s.Extent.Text.Contains("throw \"-AgentUpdateFeedUrl")).Extent.Text;
        var run = await RunAsync($"param([string]$AgentUpdateFeedUrl)\r\nSet-StrictMode -Version Latest\r\n{check}\r\n'accepted'", arguments: $"-AgentUpdateFeedUrl \"{feed}\"");
        Assert.Equal(accepted, run.StandardOutput.Contains("accepted"));
    }

    /// <summary>
    /// The generated scripts leave a 32-bit host too, on any processor: as on ARM64, the variable that names it does not say AMD64.
    /// Only their relaunch is run; the rest of them writes to HKLM.
    /// </summary>
    [Theory]
    [InlineData("enrollment")]
    [InlineData("settings")]
    public async Task A_generated_script_leaves_a_32_bit_host_whatever_the_processor(string kind)
    {
        var text = kind == "settings"
            ? SettingsExporter.ToPowerShell(new SettingsDocument())
            : ProvisioningSnippets.PowerShell("https://cloud.example.invalid", Guid.NewGuid(), "a key");
        var script = Parser.ParseInput(text, out _, out var errors);
        Assert.Empty(errors);
        var relaunch = Assert.Single(script.EndBlock.Statements, s => s is IfStatementAst && s.Extent.Text.Contains("SysNative")).Extent.Text;

        var run = await RunAsync($$"""
            [CmdletBinding(SupportsShouldProcess)]
            {{script.ParamBlock.Extent.Text}}
            $ErrorActionPreference = 'Stop'
            $env:PROCESSOR_ARCHITEW6432 = 'ARM64'
            {{relaunch}}
            "64-bit: $([Environment]::Is64BitProcess)"
            """, x86: true);

        Assert.True(run.ExitCode == 0, run.StandardError);
        Assert.Contains("64-bit: True", run.StandardOutput);
    }

    // ---------------------------------------------------------------------------------------------------- replacing the binaries

    private string Source => Path.Combine(_folder, "package", "Service");
    private string Installed => Path.Combine(_folder, "App Monitor", "Service");

    private void Prepare(bool installed = true)
    {
        Write(Source, "agent.exe", "new");
        Write(Path.Combine(Source, "sub"), "added.dll", "new");
        if (!installed) return;
        Write(Installed, "agent.exe", "old");
        Write(Installed, "removed.dll", "old");
    }

    private static void Write(string folder, string name, string text)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name), text);
        // robocopy takes files of the same size and time for the same file, and "old" and "new" can be written within one tick.
        if (text != "new") File.SetLastWriteTimeUtc(Path.Combine(folder, name), DateTime.UtcNow.AddDays(-1));
    }

    private static string Agent(string folder) => File.ReadAllText(Path.Combine(folder, "agent.exe"));

    private Task<ProcessRunResult> RunPayloadAsync(string body, string stop = "") => RunAsync($$"""
        Set-StrictMode -Version Latest
        $ErrorActionPreference = 'Stop'
        {{Functions(Parse(Install), Payload)}}
        function Get-Acl { throw "Windows PowerShell cannot load this command when PowerShell 7 started the program that started it." }
        function Stop-AgentProcesses { param([string[]]$Names) Write-Host ('STOP ' + ($Names -join ',')); {{stop}} }
        $source = '{{Source}}'; $installed = '{{Installed}}'
        $replace = @{ Source = $source; Destination = $installed; LockingProcesses = @('agent'); DelaySeconds = 0 }
        {{body}}
        """);

    private void AssertNewIsInstalled()
    {
        Assert.Equal("new", Agent(Installed));
        Assert.True(File.Exists(Path.Combine(Installed, "sub", "added.dll")));
        Assert.False(File.Exists(Path.Combine(Installed, "removed.dll")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_new_folder_is_complete_before_the_installed_one_is_touched_and_replaces_it_by_renaming(bool installed)
    {
        Prepare(installed);
        Write(Installed + ".new", "half-written.dll", "from an interrupted run");

        var run = await RunPayloadAsync("""
            $staged = New-StagedPayload -Source $source -Destination $installed
            "staged: $staged"
            "installed: $(if (Test-Path $installed) { Get-Content "$installed\agent.exe" })"
            "new: $(Get-Content "$installed.new\agent.exe") $((Get-ChildItem "$installed.new" -Recurse).Name -join ',')"
            Switch-PayloadFolder @replace
            """);

        Assert.True(run.ExitCode == 0, run.StandardOutput + run.StandardError);
        Assert.Contains("staged: True", run.StandardOutput);
        Assert.Contains($"installed: {(installed ? "old" : "")}", run.StandardOutput);
        Assert.Contains("new: new", run.StandardOutput);
        Assert.DoesNotContain("half-written", run.StandardOutput);
        AssertNewIsInstalled();
        Assert.False(Directory.Exists(Installed + ".new"));
        Assert.Equal(installed, Directory.Exists(Installed + ".old"));   // the way back, deleted once the service runs
    }

    [Fact]
    public async Task A_copy_that_fails_leaves_the_installed_folder_as_it_was()
    {
        Prepare();
        using var locked = new FileStream(Path.Combine(Source, "agent.exe"), FileMode.Open, FileAccess.Read, FileShare.None);

        var run = await RunPayloadAsync("New-StagedPayload -Source $source -Destination $installed");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("robocopy", run.StandardError);
        Assert.Equal("old", Agent(Installed));
        Assert.True(File.Exists(Path.Combine(Installed, "removed.dll")));
        Assert.False(Directory.Exists(Installed + ".new"));
    }

    /// <summary>A tray agent that came back after it was stopped keeps its folder from being renamed.</summary>
    [Fact]
    public async Task Processes_that_hold_the_folder_are_stopped_again_and_the_rename_is_tried_again()
    {
        Prepare();
        var run = await RunPayloadAsync("""
            New-StagedPayload -Source $source -Destination $installed | Out-Null
            $script:held = [System.IO.File]::Open("$installed\agent.exe", 'Open', 'Read', 'Read')
            Switch-PayloadFolder @replace
            """, stop: "$script:held.Dispose()");

        Assert.True(run.ExitCode == 0, run.StandardOutput + run.StandardError);
        Assert.Contains("STOP agent", run.StandardOutput);
        AssertNewIsInstalled();
        Assert.Equal("old", Agent(Installed + ".old"));
    }

    [Fact]
    public async Task A_folder_that_can_never_be_renamed_is_copied_into_as_before()
    {
        Prepare();
        // Held in a way that allows the file to be left alone by the copy, but not its folder to be renamed.
        Write(Path.Combine(Source, "sub"), "held.txt", "same");
        Write(Path.Combine(Installed, "sub"), "held.txt", "same");
        File.SetLastWriteTimeUtc(Path.Combine(Installed, "sub", "held.txt"), File.GetLastWriteTimeUtc(Path.Combine(Source, "sub", "held.txt")));
        using var held = new FileStream(Path.Combine(Installed, "sub", "held.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);

        var run = await RunPayloadAsync("New-StagedPayload -Source $source -Destination $installed | Out-Null; Switch-PayloadFolder @replace");

        Assert.True(run.ExitCode == 0, run.StandardOutput + run.StandardError);
        Assert.Contains("copying into it instead", run.StandardOutput);
        AssertNewIsInstalled();
    }

    [Fact]
    public async Task When_the_new_folder_cannot_take_its_place_the_old_one_is_put_back_and_copied_into()
    {
        Prepare();
        var run = await RunPayloadAsync("""
            New-StagedPayload -Source $source -Destination $installed | Out-Null
            $held = [System.IO.File]::Open("$installed.new\agent.exe", 'Open', 'Read', 'Read')
            Switch-PayloadFolder @replace
            """);

        Assert.True(run.ExitCode == 0, run.StandardOutput + run.StandardError);
        Assert.Contains("has been put back", run.StandardOutput);
        AssertNewIsInstalled();
        Assert.False(Directory.Exists(Installed + ".old"));
    }

    [Theory]
    [InlineData(false, "old")]     // a power cut between the two renames
    [InlineData(true, "current")]  // the replaced folder of a finished run: not an older agent to go back to
    public async Task Only_a_missing_folder_is_put_back(bool present, string expected)
    {
        Write(Installed + ".old", "agent.exe", "old");
        Write(Installed + ".new", "agent.exe", "new");
        if (present) Write(Installed, "agent.exe", "current");

        var run = await RunPayloadAsync("Restore-PayloadFolder -Destination $installed -DelaySeconds 0");

        Assert.True(run.ExitCode == 0, run.StandardOutput + run.StandardError);
        Assert.Equal(expected, Agent(Installed));
        Assert.Equal(present, Directory.Exists(Installed + ".old"));
    }

    [Fact]
    public async Task A_second_copy_is_only_made_with_room_to_spare()
    {
        Prepare();
        var run = await RunPayloadAsync("""
            foreach ($free in @(100MB, 200MB, 201MB)) { "$($free / 1MB): $(Test-PayloadSpace -Sources @($source) -InstallDir $installed -FreeBytes $free)" }
            "unknown: $(Test-PayloadSpace -Sources @($source) -InstallDir '\\server\share\x')"
            """);
        Assert.Equal(["100: False", "200: False", "201: True", "unknown: True"], run.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [Fact]
    public async Task Permissions_given_to_the_installed_folder_go_with_it()
    {
        Prepare();
        var folder = new DirectoryInfo(Installed);
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var before = folder.GetAccessControl(AccessControlSections.Access);
        before.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(before);
        var expected = Rules(Installed);

        var run = await RunPayloadAsync("New-StagedPayload -Source $source -Destination $installed | Out-Null; Switch-PayloadFolder @replace");

        Assert.True(run.ExitCode == 0, run.StandardOutput + run.StandardError);
        AssertNewIsInstalled();
        Assert.Equal(expected, Rules(Installed));
        Assert.Contains(";;;WD)", new FileInfo(Path.Combine(Installed, "agent.exe")).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access));

        static string[] Rules(string path) => [.. new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => $"{r.IdentityReference} {r.FileSystemRights} {r.AccessControlType} {r.InheritanceFlags} {r.IsInherited}").Order()];
    }

    /// <summary>The script's own order and trap: nothing is stopped before the copies are complete, and the service is replaced last.</summary>
    [Fact]
    public void The_copies_are_made_before_anything_is_stopped_and_the_service_is_replaced_last()
    {
        var script = Parse(Install);
        int Position(string command) => script.FindAll(a => a is CommandAst c && c.GetCommandName() == command && Enclosing(a) is null, true)
            .Select(a => a.Extent.StartOffset).DefaultIfEmpty(-1).First();
        Assert.InRange(Position("New-StagedPayload"), 1, Position("Stop-Service"));
        Assert.InRange(Position("Stop-Service"), 1, Position("Switch-PayloadFolder"));
        Assert.InRange(Position("Switch-PayloadFolder"), 1, Position("Protect-DataFolder"));

        var payloads = Assert.Single(script.EndBlock.Statements, s => s is AssignmentStatementAst a && a.Left.Extent.Text == "$payloads").Extent.Text;
        Assert.InRange(payloads.IndexOf("$traySource", StringComparison.Ordinal), 1, payloads.IndexOf("$adminSource", StringComparison.Ordinal));
        Assert.InRange(payloads.IndexOf("$adminSource", StringComparison.Ordinal), 1, payloads.IndexOf("$serviceSource", StringComparison.Ordinal));

        static Ast? Enclosing(Ast a) { for (var p = a.Parent; p is not null; p = p.Parent) if (p is FunctionDefinitionAst) return p; return null; }
    }

    /// <summary>The script's own statements for the three folders, from an interrupted earlier run to the clean-up; "disk" is what the space check says.</summary>
    [Theory]
    [InlineData("$true", true)]
    [InlineData("$false", false)]
    public async Task The_whole_replacement_starts_from_an_interrupted_run_and_leaves_nothing_behind(string disk, bool renamed)
    {
        var root = Path.GetDirectoryName(Installed)!;
        foreach (var name in new[] { "Tray", "Admin", "Service" }) Write(Path.Combine(_folder, "package", name), "agent.exe", "new");
        Write(Path.Combine(root, "Tray.old"), "agent.exe", "old");   // the last run ended between the two renames
        Write(Path.Combine(root, "Tray.new"), "agent.exe", "");
        Write(Path.Combine(root, "Admin"), "agent.exe", "old");
        Write(Path.Combine(root, "Admin.old"), "agent.exe", "older");
        Write(Installed, "agent.exe", "old");

        var script = Parse(Install);
        string Statement(string marker) => Assert.Single(script.EndBlock.Statements, s => s is AssignmentStatementAst or IfStatementAst && s.Extent.Text.StartsWith(marker, StringComparison.Ordinal)).Extent.Text;
        var run = await RunPayloadAsync($$"""
            function Test-PayloadSpace { {{disk}} }
            function Invoke-Replacement {
                [CmdletBinding(SupportsShouldProcess = $true)] param()
                $InstallDir = '{{root}}'; $hasAdminPayload = $true
                $traySource = '{{Path.Combine(_folder, "package", "Tray")}}'; $adminSource = '{{Path.Combine(_folder, "package", "Admin")}}'; $serviceSource = $source
                $trayInstallDir = "$InstallDir\Tray"; $adminInstallDir = "$InstallDir\Admin"; $serviceInstallDir = $installed
                {{Statement("$payloads = ")}}
                {{Statement("if ($PSCmdlet.ShouldProcess($InstallDir, 'Copy payload'))")}}
                "before: $(foreach ($p in $payloads) { Get-Content "$($p.Destination)\agent.exe" })"
                {{Statement("if ($PSCmdlet.ShouldProcess($InstallDir, 'Replace binaries'))")}}
                {{Statement("if (-not $WhatIfPreference)")}}
            }
            Invoke-Replacement
            """);

        Assert.True(run.ExitCode == 0, run.StandardOutput + run.StandardError);
        Assert.Contains("before: old old old", run.StandardOutput);
        Assert.Equal(renamed, run.StandardOutput.Contains("Replaced "));
        Assert.Equal(["Admin", "Service", "Tray"], Directory.GetDirectories(root).Select(Path.GetFileName).Order());
        Assert.All(Directory.GetDirectories(root), folder => Assert.Equal("new", Agent(folder)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // the copy failed while the agent still ran: there is nothing to start again
    public async Task A_failure_puts_a_missing_folder_back_before_the_service_is_started_again(bool stopped)
    {
        Write(Installed + ".old", "agent.exe", "old");
        var trap = Assert.Single(Parse(Install).EndBlock.Traps).Extent.Text;
        var run = await RunPayloadAsync($$"""
            $ServiceName = 'none'; $NoStart = $false; $script:TranscriptStarted = $false
            $script:PayloadSwitching = ${{stopped}}; $script:AgentDown = ${{stopped}}
            $payloads = @(@{ Destination = $installed })
            function Get-ServiceOrNull { param($Name) 'a service' }
            function Start-Service { param($Name, $ErrorAction) Write-Host "START $(Get-Content "$installed\agent.exe")" }
            throw 'the tray says no'
            {{trap}}
            """);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("the tray says no", run.StandardError);
        Assert.Equal(stopped, run.StandardOutput.Contains("START old"));
        Assert.Equal(stopped, Directory.Exists(Installed));
    }

    /// <summary>
    /// The installer runs as administrator, and whatever it starts inherits that: a tray agent started here installed the
    /// user's applications as administrator. The service starts it with the user's own token (TrayLauncher).
    /// </summary>
    [Fact]
    public void The_installer_leaves_starting_the_tray_agent_to_the_service()
    {
        var commands = Parse(Install).FindAll(a => a is CommandAst, true).Cast<CommandAst>().ToList();

        Assert.Contains(commands, c => c.GetCommandName() == "Start-Service");
        Assert.DoesNotContain(commands, c => c.GetCommandName() is "Start-Process" or "Invoke-Item" or "explorer.exe");
        Assert.DoesNotContain(commands, c => c.CommandElements[0].Extent.Text.Contains("tray", StringComparison.OrdinalIgnoreCase));
    }
}
