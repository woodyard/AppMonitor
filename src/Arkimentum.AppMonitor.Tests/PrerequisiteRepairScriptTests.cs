using System.Management.Automation.Language;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Prerequisites;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// The winget repair script, run for real under Windows PowerShell 5.1 with the command line the service uses. Every command
/// in it that would reach the network or install something is replaced by a function; <see cref="Every_command_is_stubbed"/>
/// makes sure none is missed when the script changes.
/// </summary>
public class PrerequisiteRepairScriptTests
{
    private static readonly string[] Stubbed =
    [
        "Get-PackageProvider", "Install-PackageProvider", "Get-Module", "Get-PSRepository", "Set-PSRepository", "Install-Module", "Import-Module",
        "Repair-WinGetPackageManager", "Invoke-RestMethod", "Invoke-WebRequest", "Expand-Archive", "Add-AppxProvisionedPackage", "Get-ChildItem",
    ];

    /// <summary>Commands that touch nothing outside the run's own folder.</summary>
    private static readonly string[] Harmless =
        ["Write-Host", "Out-Null", "Where-Object", "Select-Object", "Join-Path", "New-Item", "Test-Path", "Remove-Item", "Try-ModuleRepair", "Try-ManualProvision"];

    /// <summary>Stubs that succeed and, like the real module may, emit objects - also a false one.</summary>
    private const string Stubs = """
        function Get-PackageProvider { }
        function Install-PackageProvider { 'a provider' }
        function Get-Module { }
        function Get-PSRepository { }
        function Set-PSRepository { 'a repository' }
        function Install-Module { 'a module' }
        function Import-Module { 'an imported module' }
        function Repair-WinGetPackageManager { $false; 'emitted by the repair'; REPAIR }
        function Invoke-RestMethod {
            Write-Host ("PROXY=" + $ProxyUrl)
            if (($args -join ' ') -like '*nuget.org*') { return @{ versions = @('2.7.0', '2.8.6', '2.9.0-preview') } }
            return @{ assets = @(@{ name = 'App.msixbundle'; browser_download_url = 'x' }, @{ name = 'App_License1.xml'; browser_download_url = 'y' }) }
        }
        function Invoke-WebRequest { 'a response' }
        function Expand-Archive { }
        function Get-ChildItem { @{ FullName = 'xaml.appx' } }
        function Add-AppxProvisionedPackage { PROVISION }
        """;

    private static async Task<ProcessRunResult> RunAsync(string repair, string provision = "'provisioned'", string? proxyUrl = null)
    {
        var firstLine = PrerequisiteManager.RepairScript.IndexOf('\n') + 1;
        Assert.StartsWith("param(", PrerequisiteManager.RepairScript);
        var script = PrerequisiteManager.RepairScript[..firstLine]
                     + Stubs.Replace("REPAIR", repair).Replace("PROVISION", provision) + "\r\n"
                     + PrerequisiteManager.RepairScript[firstLine..];

        using var folder = RunFolder.Create(Path.Combine(Path.GetTempPath(), "AppMonitor Tests"));   // a space, as a state folder may have
        using var file = await folder.WriteFileAsync("Repair-Winget.ps1", script, CancellationToken.None);
        var powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        return await ProcessRunner.RunAsync(NullLogger.Instance, powerShell, PrerequisiteManager.RepairArguments(file.Name, folder.FullPath, proxyUrl), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void Every_command_is_stubbed()
    {
        var ast = Parser.ParseInput(PrerequisiteManager.RepairScript, out _, out var errors);
        Assert.Empty(errors);
        var commands = ast.FindAll(a => a is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>().Select(c => c.GetCommandName()).Distinct().ToList();

        Assert.Empty(commands.Except([.. Stubbed, .. Harmless], StringComparer.OrdinalIgnoreCase));
        Assert.All(Stubbed, name => Assert.Contains($"function {name} ", Stubs));
    }

    [Fact]
    public async Task A_module_repair_that_works_is_reported_and_nothing_else_runs()
    {
        var run = await RunAsync(repair: "'done'");

        Assert.Equal(0, run.ExitCode);
        Assert.DoesNotContain("manual provisioning", run.StandardOutput);
        Assert.Equal(("Repaired with Repair-WinGetPackageManager (Microsoft.WinGet.Client)", null), PrerequisiteManager.InterpretRepair(run));
    }

    [Fact]
    public async Task A_module_repair_that_fails_goes_on_to_the_manual_provisioning()
    {
        var run = await RunAsync(repair: "throw 'the module says no'");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Module repair failed: the module says no", run.StandardOutput);
        Assert.DoesNotContain("METHOD=module", run.StandardOutput);
        Assert.Equal(("Provisioned the App Installer bundle and dependencies with Add-AppxProvisionedPackage", null), PrerequisiteManager.InterpretRepair(run));
    }

    [Fact]
    public async Task When_both_ways_fail_the_last_reason_is_reported()
    {
        var run = await RunAsync(repair: "throw 'the module says no'", provision: "throw 'the image says no'");

        Assert.Equal(1, run.ExitCode);
        Assert.Equal(("Repair failed", "the image says no"), PrerequisiteManager.InterpretRepair(run));
    }

    [Fact]
    public async Task The_proxy_arrives_as_configured()
    {
        var run = await RunAsync(repair: "throw 'no'", proxyUrl: "http://proxy.contoso.test:8080/");

        Assert.Contains("PROXY=http://proxy.contoso.test:8080/", run.StandardOutput.Split('\n').Select(l => l.Trim()));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, true)]    // an administrator asked for it: only the automatic repair is switched off
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, false)]   // nothing uses winget, so nobody's request installs it
    public void The_settings_decide_whether_a_repair_may_run(bool wingetEnabled, bool autoInstall, bool force, bool allowed)
    {
        var settings = new AgentSettings { WingetEnabled = wingetEnabled, AutoInstallPrerequisites = autoInstall };

        Assert.Equal(allowed, PrerequisiteManager.RepairNotAllowed(settings, force) is null);
    }
}
