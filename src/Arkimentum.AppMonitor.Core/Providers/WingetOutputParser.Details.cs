using System.Text.RegularExpressions;
using Arkimentum.AppMonitor.Versioning;

namespace Arkimentum.AppMonitor.Providers;

/// <summary>
/// One installed row of <c>winget list --id X --exact --details</c>: what winget knows about one registration of the
/// package on this device (an MSIX package lists one row per architecture).
/// </summary>
/// <param name="Name">Package display name, from the row's <c>Name [Id]</c> header line.</param>
/// <param name="Id">Package identifier, from the same header line.</param>
/// <param name="Version">winget's version of the package ("Version:"), not the MSIX package version.</param>
/// <param name="LocalIdentifier">"Local Identifier:", e.g. <c>MSIX\Microsoft.WindowsAppRuntime.1.6_6000.519.329.0_x64__8wekyb3d8bbwe</c>.</param>
/// <param name="PackageFamilyName">"Package Family Name:" (winget prints it in lower case).</param>
/// <param name="InstallerCategory">"Installer Category:", e.g. <c>msix</c>, <c>exe</c>.</param>
/// <param name="Architecture">"Installed Architecture:", e.g. <c>X64</c>.</param>
public sealed record WingetInstalledDetails(
    string Name,
    string Id,
    string? Version,
    string? LocalIdentifier,
    string? PackageFamilyName,
    string? InstallerCategory,
    string? Architecture);

public static partial class WingetOutputParser
{
    /// <summary>
    /// A row header of <c>winget list --details</c>: <c>Name [Id]</c>, optionally preceded by the row counter winget
    /// prints when several registrations match (<c>(1/2) </c>) or by <c>Found </c>.
    /// </summary>
    [GeneratedRegex(@"^(?<counter>\(\d+/\d+\)\s*)?(?:Found\s+)?(?<name>\S.*?)\s*\[(?<id>[^\[\]\s]+)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex DetailsHeaderRegex();

    /// <summary>A <c>Key: Value</c> line of a details record (the key is letters and spaces only).</summary>
    [GeneratedRegex(@"^(?<key>[A-Za-z][A-Za-z ]*?)\s*:\s*(?<value>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex DetailsFieldRegex();

    /// <summary>An MSIX package version: four dot-separated numbers (fewer tolerated).</summary>
    [GeneratedRegex(@"^\d+(\.\d+){0,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageVersionRegex();

    /// <summary>The value of a <c>label: value</c> line in any language. No label contains a colon; French puts a no-break space before it, Chinese may use the fullwidth one.</summary>
    [GeneratedRegex(@"^[^:：]+[:：]\s*(?<value>\S.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex LabelledValueRegex();

    /// <summary>What winget prints as an installed version: a dotted or plain number, its (untranslated) "Unknown", or a bound ("&lt; 1.2").</summary>
    [GeneratedRegex(@"^(?:Unknown|(?:[<>]\s*)?v?\d+(?:\.\d.*)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex WingetVersionRegex();

    /// <summary>The local identifier at the end of a line: a word of its own that starts with winget's own prefix. An ARP one runs on to the end, spaces included.</summary>
    [GeneratedRegex(@"(?<!\S)(?<id>MSIX\\[^\s\\]+|ARP\\(?:Machine|User)\\.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex LocalIdentifierRegex();

    /// <summary>The last word of a line.</summary>
    [GeneratedRegex(@"\S+$", RegexOptions.CultureInvariant)]
    private static partial Regex LastWordRegex();

    /// <summary>The installer categories winget gives an installed classic (ARP) entry, which it prints untranslated.</summary>
    private static readonly string[] ClassicCategories = ["exe", "inno", "msi", "nullsoft", "wix", "burn", "portable", "font", "zip", "unknown"];

    /// <summary>The fields of a details record the agent reads by their English label; every other line is ignored.</summary>
    private static readonly string[] DetailsFields =
        ["Version", "Local Identifier", "Package Family Name", "Installer Category", "Installed Architecture"];

    /// <summary>
    /// Parses the output of <c>winget list --id X --exact --details</c> into one record per installed row. Never throws;
    /// returns an empty list when no record is found. Pure, so the parsing is testable. A record starts at a line that
    /// looks like <c>Name [Id]</c>, or <c>(n/m) Name [Id]</c> when there are several, and takes the lines up to the next one.
    /// Only lines at the start of the line count: the indented ones are the values of the line above (several package
    /// families, the <c>source [version]</c> lines under "Available Upgrades:", which look like a header; seen on
    /// H-SURFACELAP5).
    /// <para>
    /// winget translates the labels but not the values, so a field without its English label is read by its value and its
    /// place, see <see cref="DetailsRecord"/>. A field that cannot be told for certain stays null.
    /// </para>
    /// </summary>
    public static IReadOnlyList<WingetInstalledDetails> ParseListDetails(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];

        var records = new List<DetailsRecord>();
        foreach (var raw in CleanLines(output))
        {
            if (char.IsWhiteSpace(raw[0])) continue;
            var line = raw.TrimEnd();
            if (StartsRecord(line, records.LastOrDefault()) is { } header) records.Add(header);
            else records.LastOrDefault()?.Lines.Add(line);
        }
        return records.Select(r => r.Read()).ToList();
    }

    /// <summary>
    /// The record that begins with <paramref name="line"/>, or null when it is a line of <paramref name="current"/> (or
    /// noise). winget counts the records when there are several, so after a counted header only a counted one starts the next,
    /// and an uncounted record is the only one: a publisher "Contoso [EMEA]" under a translated label is no header.
    /// </summary>
    private static DetailsRecord? StartsRecord(string line, DetailsRecord? current)
    {
        var header = DetailsHeaderRegex().Match(line);
        if (!header.Success) return null;
        var counted = header.Groups["counter"].Success;
        if (!counted && (DetailsFieldRegex().IsMatch(line) || current is { Lines.Count: > 0 } or { Counted: true })) return null;
        return new DetailsRecord(header.Groups["name"].Value.Trim(), header.Groups["id"].Value.Trim(), counted);
    }

    /// <summary>
    /// The lines of one record, read by the English label where there is one, else by the value. winget prints a record's
    /// lines in a fixed order - version, channel, publisher, local identifier, package family, product code, upgrade code,
    /// installer category, … - and leaves out the ones without a value (winget-cli 1.30, OutputInstalledPackagesDetails).
    /// A label may lack its colon (the Korean "Local Identifier", the Russian "Package Family Name").
    /// </summary>
    private sealed record DetailsRecord(string Name, string Id, bool Counted)
    {
        public List<string> Lines { get; } = [];

        public WingetInstalledDetails Read()
        {
            var labelled = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in Lines)
            {
                var field = DetailsFieldRegex().Match(line);
                if (field.Success && DetailsFields.Contains(field.Groups["key"].Value, StringComparer.OrdinalIgnoreCase))
                    labelled.TryAdd(field.Groups["key"].Value, field.Groups["value"].Value.Trim());
            }
            string? Field(string key) => labelled.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

            var identifier = Field("Local Identifier") ?? IdentifierByValue();
            return new WingetInstalledDetails(Name, Id,
                Field("Version") ?? VersionInLine(Lines.FirstOrDefault()),
                identifier,
                Field("Package Family Name") ?? FamilyByValue(identifier),
                Field("Installer Category") ?? CategoryByValue(identifier),
                Field("Installed Architecture"));
        }

        /// <summary>The one value with winget's own <c>MSIX\</c> or <c>ARP\</c> prefix; null when there are different ones.</summary>
        private string? IdentifierByValue()
        {
            var found = Lines.Select(l => LocalIdentifierRegex().Match(l)).Where(m => m.Success).Select(m => m.Groups["id"].Value)
                .Where(v => v.StartsWith("ARP", StringComparison.Ordinal) || MsixPackageVersion(v) is not null)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return found.Count == 1 ? found[0] : null;
        }

        /// <summary>The word that ends a line and is the family of the MSIX package <paramref name="identifier"/> names, as winget prints it.</summary>
        private string? FamilyByValue(string? identifier)
        {
            if (MsixPackageVersion(identifier) is null) return null;
            var family = Install.AppxPackageProbe.FamilyFromFullName(identifier![(identifier!.IndexOf('\\') + 1)..]);
            return family is null ? null
                : Lines.Select(l => LastWordRegex().Match(l).Value).FirstOrDefault(v => string.Equals(v, family, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The value below the identifier that is one of winget's installer categories. The identifier has to agree: an MSIX
        /// package is "msix" and an ARP entry never is. Null when there is no identifier, or when several values qualify (a
        /// product code can be any word).
        /// </summary>
        private string? CategoryByValue(string? identifier)
        {
            if (identifier is null) return null;
            string[] possible = MsixPackageVersion(identifier) is not null ? ["msix"] : identifier.StartsWith("ARP", StringComparison.OrdinalIgnoreCase) ? ClassicCategories : [];
            var found = Lines.SkipWhile(l => !l.EndsWith(identifier, StringComparison.Ordinal)).Skip(1)
                .Select(l => LabelledValueRegex().Match(l).Groups["value"].Value)
                .Where(v => possible.Contains(v, StringComparer.Ordinal)).Distinct().ToList();
            return found.Count == 1 ? found[0] : null;
        }
    }

    /// <summary>
    /// The version in the line right below a header, which is where winget prints it in every language; null when the value
    /// does not look like one (winget leaves the line out when it has none, and the publisher moves up).
    /// </summary>
    private static string? VersionInLine(string? line)
    {
        if (line is null) return null;
        var value = LabelledValueRegex().Match(line).Groups["value"].Value;
        return WingetVersionRegex().IsMatch(value) ? value : null;
    }

    /// <summary>
    /// The package version in <c>winget show</c>'s output for <paramref name="id"/> in any language: the line below the
    /// <c>Name [Id]</c> header (see <see cref="VersionInLine"/>). Pure, so the parsing is testable.
    /// </summary>
    internal static string? VersionBelowHeader(string? output, string id)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var lines = CleanLines(output);
        for (var i = 0; i + 1 < lines.Count; i++)
        {
            var header = DetailsHeaderRegex().Match(lines[i]);
            if (!header.Success || !string.Equals(header.Groups["id"].Value, id, StringComparison.OrdinalIgnoreCase)) continue;
            var version = VersionInLine(lines[i + 1]);
            return VersionComparer.IsUnknown(version) ? null : version;
        }
        return null;
    }

    /// <summary>
    /// The MSIX package version in a winget Local Identifier or a package full name
    /// (<c>MSIX\&lt;Name&gt;_&lt;Version&gt;_&lt;Arch&gt;_&lt;ResourceId&gt;_&lt;PublisherId&gt;</c>, e.g. 6000.519.329.0), or null
    /// when it is not one. Pure, so the parsing is testable. A package name never contains an underscore, so the version
    /// is always the second of the five underscore-separated parts.
    /// </summary>
    public static string? MsixPackageVersion(string? localIdentifier)
    {
        if (string.IsNullOrWhiteSpace(localIdentifier)) return null;
        var fullName = localIdentifier.Trim();
        const string prefix = @"MSIX\";
        if (fullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) fullName = fullName[prefix.Length..];
        else if (fullName.Contains('\\')) return null;   // ARP\… and other pseudo ids

        var parts = fullName.Split('_');
        if (parts.Length != 5 || parts[0].Length == 0) return null;
        return PackageVersionRegex().IsMatch(parts[1]) ? parts[1] : null;
    }

    /// <summary>The highest MSIX package version among the rows' Local Identifiers, or null when none has one.</summary>
    public static string? HighestMsixPackageVersion(IEnumerable<WingetInstalledDetails> rows) =>
        rows.Select(r => MsixPackageVersion(r.LocalIdentifier))
            .Where(v => v is not null)
            .OrderByDescending(v => v, VersionComparer.Instance)
            .FirstOrDefault();
}
