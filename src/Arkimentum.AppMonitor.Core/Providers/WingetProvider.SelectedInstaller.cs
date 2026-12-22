using System.Text.RegularExpressions;

namespace Arkimentum.AppMonitor.Providers;

/// <summary>
/// Reading from <c>winget show</c> that it did select an installer. winget prints "No applicable installer found" under
/// "Installer:" and still exits 0, in the language of the account it runs as, so neither the exit code nor the absence of the
/// English message says that there is one. Before anything is uninstalled the output must name the installer.
/// </summary>
public sealed partial class WingetProvider
{
    [GeneratedRegex(@"^[^:：]+[:：]\s*(?<type>(?:msix|appx|msi|wix|burn|exe|inno|nullsoft|zip|portable|msstore|pwa|font)(?:\s*\([a-z]+\))?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabelledInstallerTypeRegex();

    [GeneratedRegex(@"(?<![0-9a-fA-F])[0-9a-fA-F]{64}(?![0-9a-fA-F])", RegexOptions.CultureInvariant)]
    private static partial Regex InstallerHashRegex();

    /// <summary>
    /// The lines of the last section of <c>winget show</c>'s output, which is the installer's: a heading at the start of the
    /// line that ends with a colon, followed by indented lines. The labels are localized, the layout is not. Empty when the
    /// output does not end with such a section. Pure.
    /// </summary>
    internal static IReadOnlyList<string> InstallerSection(string? showOutput)
    {
        if (string.IsNullOrWhiteSpace(showOutput)) return [];
        var section = new List<string>();
        foreach (var raw in showOutput.Split('\n').Reverse())
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var line = raw.TrimEnd();
            if (char.IsWhiteSpace(line[0])) { section.Add(line.Trim()); continue; }
            if (line[^1] is not (':' or '：')) return [];
            section.Reverse();
            return section;
        }
        return [];
    }

    /// <summary>The installer type of a <c>winget show</c> in another language: a "label: type" line of the installer section whose value is one of winget's (untranslated) types. Pure.</summary>
    private static string? ParseLocalizedInstallerType(string? showOutput) =>
        InstallerSection(showOutput).Select(l => LabelledInstallerTypeRegex().Match(l)).FirstOrDefault(m => m.Success)?.Groups["type"].Value;

    /// <summary>
    /// Whether <c>winget show</c>'s output names the installer it selected: its type, its URL, or its SHA-256 in the
    /// installer section. Pure, so the rule is testable.
    /// </summary>
    internal static bool NamesInstaller(string? showOutput) =>
        ParseInstallerType(showOutput) is not null
        || ParseInstallerUrl(showOutput) is not null
        || InstallerSection(showOutput).Any(l => InstallerHashRegex().IsMatch(l));

    /// <summary>
    /// Whether <c>winget show</c> names an installer but not a type the agent can read, so it may as well be a portable
    /// package or a classic installer: nothing may be decided in its favour. Pure.
    /// </summary>
    internal static bool HasUnreadableInstallerType(string? showOutput) =>
        ParseInstallerType(showOutput) is null && NamesInstaller(showOutput);
}
