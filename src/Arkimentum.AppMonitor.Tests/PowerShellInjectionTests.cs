using System.Management.Automation.Language;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Arkimentum.AppMonitor.Configuration;
using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// Text from outside in PowerShell source. PowerShell ends a single-quoted string at U+2018, U+2019, U+201A and U+201B too, so
/// a file name a web server sent could carry commands into an MSIX install running as SYSTEM.
/// </summary>
public sealed class PowerShellInjectionTests : IDisposable
{
    private const string SingleQuotes = "'\u2018\u2019\u201A\u201B", DoubleQuotes = "\"\u201C\u201D\u201E";
    private static readonly ExecutionContextInfo User = new() { IsSystem = false, SessionId = 1, UserSid = "S-1-5-21-1-2-3-1001" };

    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Arkimentum.AppMonitor.Tests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private static string WindowsPowerShell => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    // ---------------------------------------------------------------- the install command

    public static TheoryData<char> Quotes => [.. SingleQuotes];

    [Theory]
    [MemberData(nameof(Quotes))]
    public void A_path_stays_one_argument_whatever_quotes_it_has(char quote)
    {
        var path = $@"C:\Users\O{quote}Brien\x{quote}; Invoke-Payload; {quote}.msix";
        foreach (var context in new[] { User, ExecutionContextInfo.System })
        {
            var (_, arguments) = InstallerRunner.BuildCommand(path, InstallerType.Msix, null, context);
            var command = arguments[(arguments.IndexOf("-Command \"", StringComparison.Ordinal) + 10)..^1].Replace("\\\"", "\"");

            var script = Parser.ParseInput(command, out _, out var errors);

            Assert.Empty(errors);
            var commands = script.FindAll(a => a is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>().Select(c => c.GetCommandName()).ToList();
            Assert.Equal(context.IsSystem ? ["Add-AppxProvisionedPackage", "Out-Null", "Add-AppxPackage", "Write-Output"] : ["Add-AppxPackage"], commands);
            Assert.All(script.FindAll(a => a is StringConstantExpressionAst { StringConstantType: StringConstantType.SingleQuoted } s && s.Value.EndsWith(".msix", StringComparison.Ordinal), true),
                a => Assert.Equal(path, ((StringConstantExpressionAst)a).Value));
        }
    }

    /// <summary>
    /// The real command under Windows PowerShell 5.1. The file does not exist, so nothing is installed either way; the payload
    /// (make an empty file) stands in an argument, which PowerShell evaluates before the command it belongs to runs.
    /// </summary>
    [Theory]
    [InlineData('\'')]
    [InlineData('\u2019')]
    [InlineData('\u201B')]
    public async Task A_file_name_cannot_run_a_command_in_Windows_PowerShell(char quote)
    {
        var file = Path.Combine(_folder, $"a{quote} $(New-Item payload-ran -ItemType File) {quote}.msix");
        var (exe, arguments) = InstallerRunner.BuildCommand(file, InstallerType.Msix, null, User);

        var run = await ProcessRunner.RunAsync(NullLogger.Instance, exe, arguments, TimeSpan.FromMinutes(3), workingDirectory: _folder);

        Assert.True(run.Started);
        Assert.False(run.TimedOut);
        Assert.NotEqual(0, run.ExitCode);
        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public async Task Windows_PowerShell_reads_an_escaped_text_back_unchanged()
    {
        var value = $"a{SingleQuotes}b; exit 7; #{DoubleQuotes[1..]}$(exit 8)`n %PATH% \u00E6 \u0412";
        // As numbers, so the console's code page has no say in the comparison.
        var command = $"$s={PowerShellLiteral.Quote(value)}; ($s.ToCharArray() | ForEach-Object {{ [int]$_ }}) -join ','";

        var run = await ProcessRunner.RunAsync(NullLogger.Instance, WindowsPowerShell, $"-NoProfile -NonInteractive -Command \"{command}\"", TimeSpan.FromMinutes(3));

        Assert.Equal(string.Join(',', value.Select(c => (int)c)), run.StandardOutput.Trim());
    }

    [Fact]
    public void Escaping_agrees_with_PowerShells_own()
    {
        foreach (var c in Enumerable.Range(1, char.MaxValue).Select(i => (char)i).Where(c => !char.IsSurrogate(c)))
        {
            Assert.Equal(CodeGeneration.EscapeSingleQuotedStringContent($"a{c}b"), PowerShellLiteral.EscapeSingleQuoted($"a{c}b"));
        }
        foreach (var c in DoubleQuotes + "`$")
        {
            var expression = Parser.ParseInput($"\"{PowerShellLiteral.EscapeDoubleQuoted($"a{c}(b){c}")}\"", out _, out var errors).Find(a => a is StringConstantExpressionAst, true);
            Assert.Empty(errors);
            Assert.Equal($"a{c}(b){c}", ((StringConstantExpressionAst)expression!).Value);
        }
    }

    // ---------------------------------------------------------------- the file name of a download

    [Theory]
    [InlineData("VSCodeSetup-x64-1.137.0.exe", InstallerType.Exe, "VSCodeSetup-x64-1.137.0.exe")]
    [InlineData("Setup (x64) 1.0.exe", InstallerType.Exe, "Setup__x64__1.0.exe")]
    [InlineData("x\u2019; calc; \u2019.msix", InstallerType.Msix, "x___calc___.msix")]
    [InlineData("App.MSIXBUNDLE", InstallerType.Msix, "App.MSIXBUNDLE")]
    [InlineData("app.exe.", InstallerType.Exe, "app.exe")]
    [InlineData(".hidden.exe", InstallerType.Exe, "hidden.exe")]
    [InlineData(@"..\..\Windows\evil.exe", InstallerType.Exe, "evil.exe")]
    [InlineData("C:evil.exe", InstallerType.Exe, "evil.exe")]
    [InlineData("setup.exe:stream.exe", InstallerType.Exe, "setup.exe_stream.exe")]
    [InlineData("download.php", InstallerType.Exe, null)]      // not an installer of that type: the agent makes a name
    [InlineData("setup.exe", InstallerType.Msi, null)]
    [InlineData("setup.cmd", InstallerType.Exe, null)]
    [InlineData("\u5B89\u88C5.exe", InstallerType.Exe, null)]  // nothing of the name is left
    [InlineData("setup.exe\u2019", InstallerType.Exe, null)]
    [InlineData("nul.exe", InstallerType.Exe, null)]
    [InlineData("COM1.setup.msi", InstallerType.Msi, null)]
    [InlineData("common.msi", InstallerType.Msi, "common.msi")]
    [InlineData("...", InstallerType.Exe, null)]
    [InlineData("exe", InstallerType.Exe, null)]
    [InlineData("", InstallerType.Exe, null)]
    [InlineData(null, InstallerType.Exe, null)]
    public void Only_plain_characters_of_a_servers_file_name_are_kept(string? name, InstallerType type, string? expected) =>
        Assert.Equal(expected, WebProvider.SafeInstallerName(name, type));

    [Fact]
    public void A_long_name_keeps_its_end()
    {
        var name = WebProvider.SafeInstallerName(new string('a', 300) + "-1.2.msi", InstallerType.Msi)!;
        Assert.Equal(120, name.Length);
        Assert.EndsWith("a-1.2.msi", name);
    }

    [Theory]
    [InlineData("payload\u2019.php", "https://example.test/files/app-2.0.msix", "contoso", "app-2.0.msix")]   // the URL's name instead
    [InlineData(null, "https://example.test/files/a%E2%80%99%3Bcalc%3B%E2%80%99.msix", "contoso", "a__calc__.msix")]
    [InlineData("payload\u2019.php", "https://example.test/get?id=1", "contoso", @"^contoso-\d{14}\.msix$")]
    [InlineData(null, "https://example.test/get", "con", @"^arkimentum-update-[0-9a-f]{32}\.msix$")]
    [InlineData(null, "https://example.test/get", "7\u2019zip", @"^7_zip-\d{14}\.msix$")]
    public void The_name_comes_from_the_header_then_the_url_then_the_agent(string? header, string url, string appId, string expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]), RequestMessage = new HttpRequestMessage(HttpMethod.Get, url) };
        if (header is not null) response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = header };

        var name = WebProvider.ResolveFileName(response, url, appId, InstallerType.Msix);

        if (expected.StartsWith('^')) Assert.Matches(expected, name);
        else Assert.Equal(expected, name);
    }

    // ---------------------------------------------------------------- the exported deployment script

    [Fact]
    public void A_profile_cannot_put_commands_into_the_exported_script()
    {
        var hostile = $"x{SingleQuotes}; Invoke-Payload; \n Invoke-Payload #> Invoke-Payload \u201D; Invoke-Payload; $(Invoke-Payload) `";
        var document = new SettingsDocument { Description = hostile };
        document.Global["LogDirectory"] = SettingValue.From(hostile);
        document.GetOrAddApp(hostile)["DisplayName"] = SettingValue.From(hostile);
        document.Apps[hostile]["ProcessNames"] = SettingValue.From([hostile, "b"]);

        var script = Parser.ParseInput(SettingsExporter.ToPowerShell(document), out _, out var errors);

        Assert.Empty(errors);
        Assert.DoesNotContain("Invoke-Payload", script.FindAll(a => a is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>().Select(c => c.GetCommandName()));
        Assert.Contains(script.FindAll(a => a is StringConstantExpressionAst, true), a => ((StringConstantExpressionAst)a).Value == hostile);
    }

    [Fact]
    public async Task Windows_PowerShell_reads_a_saved_script_in_the_encoding_it_was_written_in()
    {
        // UTF-8 of this letter is D0 92, and 92 is a typographic quote in the ANSI code page.
        const string name = "\u0412\u0438\u0434\u0435\u043E";
        var file = Path.Combine(_folder, "settings.ps1");
        File.WriteAllText(file, $"[int[]][char[]]{PowerShellLiteral.Quote(name)} -join ','", SettingsExporter.FileEncoding(SettingsExportFormat.PowerShell));

        var run = await ProcessRunner.RunAsync(NullLogger.Instance, WindowsPowerShell, $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{file}\"", TimeSpan.FromMinutes(3));

        Assert.Equal(string.Join(',', name.Select(c => (int)c)), run.StandardOutput.Trim());
        Assert.Empty(SettingsExporter.FileEncoding(SettingsExportFormat.Json).GetPreamble());
    }
}
