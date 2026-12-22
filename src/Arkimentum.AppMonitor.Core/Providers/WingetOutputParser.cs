using System.Text.RegularExpressions;
using Arkimentum.AppMonitor.Versioning;

namespace Arkimentum.AppMonitor.Providers;

/// <summary>One row of a winget <c>list</c> / <c>upgrade</c> table.</summary>
/// <param name="Name">Package display name (may be truncated with an ellipsis by winget).</param>
/// <param name="Id">Package identifier, e.g. <c>7zip.7zip</c>.</param>
/// <param name="Version">Installed version, or <c>Unknown</c>.</param>
/// <param name="Available">Available version; empty when winget did not print one.</param>
/// <param name="Source">Source name, e.g. <c>winget</c>; empty for packages without a source.</param>
public sealed record WingetRow(string Name, string Id, string Version, string Available, string Source)
{
    public bool HasAvailable => !string.IsNullOrWhiteSpace(Available);

    /// <summary>True when winget printed a truncated (ellipsised) cell for this row.</summary>
    public bool IsTruncated =>
        Name.EndsWith('…') || Id.EndsWith('…') || Version.EndsWith('…') || Available.EndsWith('…');

    /// <summary>
    /// Set when SYSTEM's listing showed this row as a provisioned MSIX bundle: the bundle's own version, which winget
    /// printed, while <see cref="Version"/> now holds the version of the family's package (empty when unknown). See
    /// <see cref="Install.MsixBundleIndex.Resolve"/>. Null for every row winget's output stands for as it is.
    /// </summary>
    public string? MsixBundleVersion { get; init; }
}

/// <summary>
/// Pure parser for winget's fixed-width console tables. winget left-aligns and space-pads every column, so the only
/// reliable way to split a row is to take the column start offsets from the header line and slice by them; splitting on
/// whitespace breaks on names that contain spaces ("7-Zip 26.02 (x64 edition)").
/// </summary>
public static partial class WingetOutputParser
{
    /// <summary>Ellipsis character winget uses when a cell does not fit the column.</summary>
    public const char Ellipsis = '…';

    private const char Esc = '\u001b';
    private const char Bom = '\uFEFF';

    private static readonly string[] KnownColumns = ["Name", "Id", "Version", "Available", "Source"];

    [GeneratedRegex(@"\S+", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderTokenRegex();

    [GeneratedRegex(@"^\s*\d{1,3}(\.\d+)?\s*%", RegexOptions.CultureInvariant)]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"^\s*\d+\s+(upgrades?|packages?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FooterCountRegex();

    /// <summary>Messages winget prints when nothing matched the query.</summary>
    private static readonly string[] NotInstalledMarkers =
    [
        "No installed package found matching input criteria",
        "No installed packages found matching input criteria",
        "No package found matching input criteria",
        "No packages found matching input criteria",
        "No applicable installed packages",
    ];

    /// <summary>winget exit code for "no installed package found matching input criteria" (0x8A150014).</summary>
    public const int ExitNoInstalledPackageFound = unchecked((int)0x8A150014);

    /// <summary>winget exit code for "no applicable upgrade found" (0x8A15002B), i.e. already up to date.</summary>
    public const int ExitNoApplicableUpgrade = unchecked((int)0x8A15002B);

    /// <summary>
    /// winget exit code for "no applicable installer found" (0x8A150010, APPINSTALLER_CLI_ERROR_NO_APPLICABLE_INSTALLER):
    /// the manifest has no installer that matches the filters given (for example <c>--scope user</c> for a package that
    /// only ships a machine-wide installer, or <c>--installer-type msix</c> for one without an MSIX build). winget ran
    /// nothing. The agent relies on this to never start a machine-wide installer in a user's session.
    /// </summary>
    public const int ExitNoApplicableInstaller = unchecked((int)0x8A150010);

    /// <summary>What <c>winget show</c> / <c>winget install</c> print when no installer matches the filters.</summary>
    public const string NoApplicableInstallerMarker = "No applicable installer found";

    /// <summary>
    /// winget exit code for "the installed package type does not match the installer type" (0x8A15008E): the product was
    /// installed with one technology (a per-user MSI, say) and the manifest only offers another (an exe wrapper).
    /// </summary>
    public const int ExitUpdateInstallTechnologyMismatch = unchecked((int)0x8A15008E);

    /// <summary>
    /// winget exit code for "multiple packages found matching input criteria" (0x8A150016,
    /// APPINSTALLER_CLI_ERROR_MULTIPLE_INSTALL_FOUND): more than one installed package matched the query, so winget
    /// asks for <c>--version</c> or <c>--all-versions</c> instead of picking one.
    /// </summary>
    public const int ExitMultiplePackagesFound = unchecked((int)0x8A150016);

    /// <summary>
    /// winget exit code for "multiple uninstall failed" (0x8A150066, APPINSTALLER_CLI_ERROR_MULTIPLE_UNINSTALL_FAILED):
    /// several registrations were uninstalled in one run and at least one of them failed, so winget reports the whole
    /// run as failed even when the others succeeded. Used for logging only; the removal is judged by what winget lists
    /// afterwards.
    /// </summary>
    public const int ExitMultipleUninstallFailed = unchecked((int)0x8A150066);

    /// <summary>
    /// winget exit code for "package already installed" (0x8A150061, APPINSTALLER_CLI_ERROR_PACKAGE_ALREADY_INSTALLED):
    /// <c>winget install</c> found the package installed and had nothing newer to put there.
    /// </summary>
    public const int ExitPackageAlreadyInstalled = unchecked((int)0x8A150061);

    /// <summary>winget exit code for "Restart your PC to finish installation" (0x8A150109): installed, a restart completes it.</summary>
    public const int ExitRebootRequiredToFinish = unchecked((int)0x8A150109);

    /// <summary>
    /// winget exit code for "Installation failed. Restart your PC then try again" (0x8A15010A,
    /// APPINSTALLER_CLI_ERROR_INSTALL_REBOOT_REQUIRED_FOR_INSTALL): the installer wants a restart before it does anything.
    /// Nothing was installed, unlike its two neighbours, so it is a failure.
    /// </summary>
    public const int ExitRebootRequiredForInstall = unchecked((int)0x8A15010A);

    /// <summary>winget exit code for "Your PC will restart to finish installation" (0x8A15010B): installed, the restart is on its way.</summary>
    public const int ExitRebootInitiated = unchecked((int)0x8A15010B);

    /// <summary>
    /// winget exit code for "another installation is already in progress" (0x8A150102,
    /// APPINSTALLER_CLI_ERROR_INSTALL_INSTALL_IN_PROGRESS): the installer answered MSI's 1618 because Windows Installer was
    /// busy with someone else's installation. Nothing was installed.
    /// </summary>
    public const int ExitInstallInProgress = unchecked((int)0x8A150102);

    /// <summary>
    /// What winget prints when the installer itself returned 1618 (ERROR_INSTALL_ALREADY_RUNNING), also when the package's
    /// manifest does not map that code and winget exits with a generic installer failure.
    /// </summary>
    public const string InstallerBusyMarker = "Installer failed with exit code: 1618";

    /// <summary>
    /// What winget (1.30, English) prints after an MSIX upgrade of an application that is running: "Successfully
    /// installed. Restart the application to complete the upgrade." Windows has staged the new package and registers it
    /// the next time the application starts; winget exits 0 and lists the old version until then.
    /// </summary>
    public const string AppRestartPendingMarker = "Restart the application to complete the upgrade";

    /// <summary>
    /// The MSIX deployment's refusal 0x80073D28 ("The package installation failed because administrator privileges are
    /// required"), which winget passes through as its exit code: the package declares restricted capabilities that only an
    /// administrator may install, such as its own Windows service (<c>packagedServices</c>, <c>localSystemServices</c>).
    /// Anthropic.Claude on H-PARALLELSVM (2026-10-21): an MSIX installer with no scope, so the user context selects it and
    /// Windows refuses it after the download. Nothing was installed.
    /// </summary>
    public const int ExitMsixRequiresAdmin = unchecked((int)0x80073D28);

    /// <summary>
    /// Whether a winget run was refused because the MSIX package needs administrator rights (<see cref="ExitMsixRequiresAdmin"/>
    /// as the exit code, or its hex code in the output, which winget prints in any language). Pure, so the rule is
    /// testable. A success never is.
    /// </summary>
    public static bool IsMsixAdminRequired(int exitCode, string? output) =>
        exitCode != 0
        && (exitCode == ExitMsixRequiresAdmin || (output?.Contains("0x80073d28", StringComparison.OrdinalIgnoreCase) ?? false));

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRunRegex();

    /// <summary>
    /// True when the output carries <see cref="AppRestartPendingMarker"/>, in any case and with any run of whitespace
    /// (a progress redraw or a line break) between its words. Pure, so the rule is testable. English only: on a Windows
    /// whose winget speaks another language the caller falls back to looking at the package's running processes.
    /// </summary>
    public static bool IsAppRestartPendingOutput(string? output) =>
        !string.IsNullOrWhiteSpace(output)
        && WhitespaceRunRegex().Replace(output, " ").Contains(AppRestartPendingMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a winget run (or a hand-over's reply) was refused because another installation held Windows Installer:
    /// exit 0x8A150102, the installer's own 1618 passed through as winget's exit code, or <see cref="InstallerBusyMarker"/>
    /// in the output (any run of whitespace between its words). Pure, so the rule is testable. A success is never busy.
    /// </summary>
    public static bool IsInstallerBusy(int exitCode, string? output) =>
        exitCode != 0
        && (exitCode is ExitInstallInProgress or Install.InstallerRunner.ExitAnotherInstallInProgress
            || (!string.IsNullOrWhiteSpace(output)
                && WhitespaceRunRegex().Replace(output, " ").Contains(InstallerBusyMarker, StringComparison.OrdinalIgnoreCase)));

    /// <summary>True when the output says the package is not installed / not found.</summary>
    public static bool IsNotInstalledOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        foreach (var marker in NotInstalledMarkers)
        {
            if (output.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Parses a winget <c>list</c> / <c>upgrade</c> table into rows. Never throws; returns an empty list when no table is present.</summary>
    public static IReadOnlyList<WingetRow> ParseListOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];

        var lines = CleanLines(output);
        if (lines.Count == 0) return [];

        // The table is "<header>\n<dashes>\n<rows...>". Locate the dashed separator; the header is the line above it.
        var sepIndex = -1;
        for (var i = 1; i < lines.Count; i++)
        {
            if (IsSeparatorLine(lines[i])) { sepIndex = i; break; }
        }
        if (sepIndex <= 0) return [];

        var columns = ParseHeader(lines[sepIndex - 1]);
        if (columns.Count < 2) return [];

        var table = new List<string[]>();
        for (var i = sepIndex + 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (IsSeparatorLine(line)) continue;
            if (FooterCountRegex().IsMatch(line)) break;          // "4 upgrades available."
            if (IsFooterLine(line)) continue;

            table.Add(SliceRow(line, columns));
        }

        var positions = MapColumns(columns, table);
        var rows = new List<WingetRow>();
        foreach (var cells in table)
        {
            string Cell(int column) => positions[column] is var at and >= 0 ? cells[at] : string.Empty;
            var (name, id) = (Cell(0), Cell(1));
            if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(name)) continue;
            rows.Add(new WingetRow(name, id, Cell(2), Cell(3), Cell(4)));
        }
        return rows;
    }

    /// <summary>
    /// Parses a single-package lookup: the row whose Id matches <paramref name="id"/> (case-insensitive), else the only
    /// row. winget lists a package once per installed version, so one id can have several rows (the .NET runtimes keep
    /// every patch release registered side by side; two PuTTY builds). Those rows are combined by
    /// <see cref="CombineInstalls"/>, so every caller - the scan and the check after an install alike - sees the highest
    /// installed version rather than whichever row winget happened to print first.
    /// </summary>
    public static WingetRow? FindById(IReadOnlyList<WingetRow> rows, string? id) => CombineInstalls(FindAllById(rows, id));

    /// <summary>Every row whose Id matches <paramref name="id"/> (case-insensitive), else every truncated row it can stand for, else the only row.</summary>
    public static IReadOnlyList<WingetRow> FindAllById(IReadOnlyList<WingetRow> rows, string? id)
    {
        if (rows.Count == 0) return [];
        if (!string.IsNullOrWhiteSpace(id))
        {
            var exact = rows.Where(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count > 0) return exact;

            // winget may truncate the Id cell; fall back to a prefix match on the non-ellipsised part.
            var truncated = rows.Where(r =>
                r.Id.EndsWith(Ellipsis) && id.StartsWith(r.Id.TrimEnd(Ellipsis), StringComparison.OrdinalIgnoreCase)).ToList();
            if (truncated.Count > 0) return truncated;
        }
        return rows.Count == 1 ? [rows[0]] : [];
    }

    /// <summary>
    /// Combines the rows of several installs of one package into one row. Pure, so the rule is testable. The highest
    /// installed version wins (a known version beats "Unknown"; on a tie the first row), and the row keeps an available
    /// version only when one of the rows names one that is newer than that highest install. So an older release that
    /// stays registered next to the current one (.NET 8.0.30 next to 8.0.31, which winget keeps offering to upgrade)
    /// does not make the package outdated, while an update beyond the newest install is still found. Returns the row
    /// itself when there is only one or nothing changes, and null for no rows.
    /// </summary>
    public static WingetRow? CombineInstalls(IReadOnlyList<WingetRow> rows)
    {
        if (rows.Count == 0) return null;
        if (rows.Count == 1) return rows[0];

        var highest = rows
            .OrderBy(r => VersionComparer.IsUnknown(r.Version))
            .ThenByDescending(r => r.Version, VersionComparer.Instance)
            .First();
        var available = rows.Where(r => r.HasAvailable)
            .Select(r => r.Available)
            .OrderByDescending(v => v, VersionComparer.Instance)
            .FirstOrDefault();
        var source = highest.Source.Length > 0 ? highest.Source : rows.FirstOrDefault(r => r.Source.Length > 0)?.Source ?? string.Empty;

        var combined = highest with
        {
            Available = VersionComparer.IsNewer(available, highest.Version) ? available! : string.Empty,
            Source = source,
        };
        return combined == highest ? highest : combined;
    }

    /// <summary>
    /// Combines the installs of one product that winget lists under several package ids (the configured alternatives
    /// of an application, or a listing row and the upgrade row that names another id). Pure, so the rule is testable.
    /// The highest installed version counts, as in <see cref="CombineInstalls"/>, but an available version only counts
    /// when it belongs to that install: from a row of the same package id (an older release of the same package side by
    /// side, the .NET rule), or from a row of another id that lists the very same installed version (the same install,
    /// correlated with two packages). An older install of another package says nothing about the newest one. Seen on
    /// H-SURFACELAP5 (2026-10-06): the MSIX Firefox 157.0.0.0 under Mozilla.Firefox.MSIX, which has nothing newer, next to a
    /// stale HKCU entry 156.0.1 under Mozilla.Firefox, whose exe package offers 157.0.1 - that offer was carried over to the
    /// MSIX copy, and every install of it failed. Null for no rows.
    /// </summary>
    public static WingetRow? CombineProductInstalls(IReadOnlyList<WingetRow> rows)
    {
        if (rows.Count <= 1) return CombineInstalls(rows);
        var highest = rows
            .OrderBy(r => VersionComparer.IsUnknown(r.Version))
            .ThenByDescending(r => r.Version, VersionComparer.Instance)
            .First();
        // The highest row first, so CombineInstalls keeps it (and its id) on a tie.
        var own = rows.Where(r => !ReferenceEquals(r, highest)
                                  && (string.Equals(r.Id, highest.Id, StringComparison.OrdinalIgnoreCase) || SameInstalledVersion(r.Version, highest.Version)))
            .Prepend(highest).ToList();
        return CombineInstalls(own);
    }

    /// <summary>Whether two installed versions are both known and equal (157.0 and 157.0.0.0 are).</summary>
    internal static bool SameInstalledVersion(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && !VersionComparer.IsUnknown(a) && !VersionComparer.IsUnknown(b)
        && VersionComparer.Compare(a, b) == 0;

    /// <summary>Removes spinner/progress artefacts, banners and empty lines. Exposed for diagnostics and tests.</summary>
    public static IReadOnlyList<string> CleanLines(string output)
    {
        var result = new List<string>();
        foreach (var raw in output.Split('\n'))
        {
            // A carriage return means the console line was overwritten; every segment is a candidate line.
            foreach (var segment in raw.Split('\r'))
            {
                var line = segment.TrimEnd().TrimStart(Bom);
                if (IsNoise(line)) continue;
                result.Add(line);
            }
        }
        return result;
    }

    /// <summary>True for spinner frames, progress bars, download counters and the winget banner.</summary>
    public static bool IsNoise(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return true;

        var t = line.Trim();

        // Spinner frames: "-", "\", "|", "/" (possibly a couple of them) - but never the long dashed separator.
        if (t.Length <= 3 && t.All(c => c is '-' or '\\' or '|' or '/')) return true;

        // Block progress bars, ANSI escapes and the winget "downloading" line.
        if (t.IndexOf(Esc) >= 0 || t.IndexOf('\b') >= 0) return true;
        // Progress-bar block characters; these never occur in a package name or version.
        foreach (var c in t)
        {
            if (c is '█' or '▓' or '▒' or '░') return true;
            if (c is >= '⠀' and <= '⣿') return true;   // braille spinner frames
        }

        if (PercentRegex().IsMatch(t)) return true;
        if (t.Contains(" KB / ", StringComparison.Ordinal) || t.Contains(" MB / ", StringComparison.Ordinal) ||
            t.Contains(" GB / ", StringComparison.Ordinal) || t.Contains(" B / ", StringComparison.Ordinal)) return true;

        // Banner / legal lines.
        if (t.StartsWith("Windows Package Manager", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.StartsWith("Copyright (c)", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.StartsWith("Microsoft Corporation. All rights reserved", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.Contains("v1.0.0.0 is now available", StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }

    private static bool IsSeparatorLine(string line)
    {
        var t = line.Trim();
        return t.Length >= 8 && t.All(c => c == '-');
    }

    private static bool IsFooterLine(string line)
    {
        var t = line.Trim();
        return t.StartsWith("The following packages", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("No newer package versions", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("No installed package", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("No available upgrade", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("package(s) have version numbers", StringComparison.OrdinalIgnoreCase)
            || t.Contains("have version numbers that cannot be determined", StringComparison.OrdinalIgnoreCase)
            || t.Contains("explicitly excluded from upgrade", StringComparison.OrdinalIgnoreCase)
            || t.Contains("upgrades available", StringComparison.OrdinalIgnoreCase)
            || t.Contains("cannot be upgraded", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct Column(string Name, int Start);

    private static List<Column> ParseHeader(string header)
    {
        var columns = new List<Column>();
        var display = new DisplayLine(header);
        foreach (Match m in HeaderTokenRegex().Matches(display.Columns))
        {
            columns.Add(new Column(display.Slice(m.Index, m.Index + m.Length), m.Index));
        }
        return columns;
    }

    private static string[] SliceRow(string text, List<Column> columns)
    {
        // Every position here is a display column (see DisplayLine), as in the header.
        var display = new DisplayLine(text);
        var line = display.Columns;
        var cells = new string[columns.Count];
        var start = columns[0].Start;

        for (var c = 0; c < columns.Count; c++)
        {
            // Where the next column starts in this particular row. winget pads with spaces, but a value that is wider
            // than the header-derived column (rare; usually winget widens the column instead) would bleed rightwards,
            // so push the boundary to the start of the next real token when the boundary lands mid-word.
            var end = c + 1 < columns.Count ? Boundary(line, columns[c + 1].Start, start) : line.Length;
            if (start >= line.Length)
            {
                cells[c] = string.Empty;
                start = end;
                continue;
            }
            if (end > line.Length) end = line.Length;
            cells[c] = end > start ? display.Slice(start, end).Trim() : string.Empty;
            start = end;
        }
        return cells;
    }

    /// <summary>
    /// Where the cell that starts at <paramref name="cellStart"/> ends. Normally that is the next column's header
    /// offset, but a value wider than its header-derived column bleeds rightwards; in that case (and in every column
    /// after it, whose header offsets are then behind the cursor) the boundary is pushed to the start of the next
    /// whitespace-separated token instead of chopping a value in half.
    /// </summary>
    private static int Boundary(string line, int headerStart, int cellStart)
    {
        if (headerStart > cellStart && headerStart < line.Length && line[headerStart - 1] == ' ')
            return headerStart;                                  // clean boundary: the previous cell ended with padding
        if (headerStart >= line.Length && headerStart > cellStart) return line.Length;

        var i = Math.Max(headerStart, cellStart);
        while (i < line.Length && line[i] != ' ') i++;            // skip the rest of the overflowing value
        while (i < line.Length && line[i] == ' ') i++;            // skip the padding
        return i;
    }

    /// <summary>
    /// Where each of <see cref="KnownColumns"/> is in the table, -1 when it is not there. A column is found by its English
    /// header, else - winget translates the headers - by its place among winget's columns, never at a place whose own
    /// header is another known name. winget leaves out a column that is empty in every row, so the first three always
    /// have their place, while the fourth of four is Available (a listing of one source) or Source (nothing to upgrade):
    /// it is Available when every value in it looks like a version, Source when none does, and neither when they differ.
    /// </summary>
    private static int[] MapColumns(List<Column> columns, List<string[]> table)
    {
        const int available = 3, source = 4;
        var positions = new int[KnownColumns.Length];
        for (var k = 0; k < KnownColumns.Length; k++)
        {
            positions[k] = columns.FindIndex(c => string.Equals(c.Name, KnownColumns[k], StringComparison.OrdinalIgnoreCase));
            if (positions[k] >= 0) continue;
            var place = columns.Count == KnownColumns.Length || (k < available && columns.Count is available or source) ? k
                : columns.Count == source && k == FourthColumn() ? available
                : -1;
            if (place >= 0 && !KnownColumns.Contains(columns[place].Name, StringComparer.OrdinalIgnoreCase)) positions[k] = place;
        }
        return positions;

        int FourthColumn()
        {
            var values = table.Select(cells => cells[available]).Where(v => v.Length > 0).ToList();
            var versions = values.Count(v => char.IsAsciiDigit(VersionComparer.Normalize(v)[0]));
            return values.Count == 0 ? -1 : versions == values.Count ? available : versions == 0 ? source : -1;
        }
    }
}
