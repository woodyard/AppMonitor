using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Inventory;
using Arkimentum.AppMonitor.Models;

namespace Arkimentum.AppMonitor.Providers;

/// <summary>
/// The service's own view of a winget id a tray agent reported. The tray resolves the id of a per-user application from
/// winget's listing in its session, by the application's detection rule, and the configured ids are only hints - so an id
/// that is not configured is normal. It is a report all the same: it has to look like an id before it is kept, and before
/// the service installs it for all users it is either configured or confirmed by the service itself, by the same rule.
/// </summary>
public static class WingetIdentity
{
    /// <summary>winget's own limit for a package identifier.</summary>
    public const int MaxIdLength = 128;

    /// <summary>
    /// Whether <paramref name="id"/> looks like one winget package id: a letter or digit, then letters, digits and
    /// <c>. _ - +</c> (ASCII), at most <see cref="MaxIdLength"/> characters. <c>Notepad++.Notepad++</c> and the store's
    /// <c>9NBLGGH4NNS1</c> pass; the <c>ARP\…</c> and <c>MSIX\…</c> pseudo ids of a listing, and lists of ids, do not. Pure.
    /// </summary>
    public static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= MaxIdLength } && char.IsAsciiLetterOrDigit(id[0])
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+');

    /// <summary>Whether <paramref name="id"/> is one of the ids an administrator configured (<c>;</c>-separated alternatives). Pure.</summary>
    public static bool IsConfigured(string? id, string? configuredIds) =>
        !string.IsNullOrWhiteSpace(id) && WingetProvider.SplitIds(configuredIds).Contains(id.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The id a tray agent reported when it may be kept - it is configured, or it looks like an id
    /// (<see cref="IsValidId"/>) - and null otherwise; the update then falls back to the configured ids. Pure.
    /// </summary>
    public static string? KeepReported(string? reportedId, string? configuredIds) =>
        reportedId?.Trim() is { } id && (IsValidId(id) || IsConfigured(id, configuredIds)) ? id : null;

    /// <summary>
    /// The package name in the headline of <c>winget show</c>, <c>Found {name} [{id}]</c>, without its first word when winget
    /// speaks another language than English ("Fandt", "Gefunden"). Null when no line ends with the id in brackets. Pure.
    /// </summary>
    public static string? ShownName(string? showOutput, string id)
    {
        if (string.IsNullOrWhiteSpace(showOutput)) return null;
        var suffix = "[" + id + "]";
        foreach (var raw in WingetOutputParser.CleanLines(showOutput))
        {
            var line = raw.Trim();
            if (!line.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            // Always "<word> <name>": the word is winget's, never part of the package's name.
            var headline = line[..^suffix.Length].Trim();
            var space = headline.IndexOf(' ');
            return space < 0 ? null : headline[(space + 1)..].Trim() is { Length: > 0 } name ? name : null;
        }
        return null;
    }

    /// <summary>The arguments of the lookup behind <see cref="RefuseAsync"/>: exactly this id, in the policy's source.</summary>
    public static string ShowArguments(string id, string? sourceName, string? globalArgs) =>
        $"show --id {id} --exact --source {Quote(string.IsNullOrWhiteSpace(sourceName) ? "winget" : sourceName.Trim())} --accept-source-agreements --disable-interactivity"
        + (string.IsNullOrWhiteSpace(globalArgs) ? string.Empty : " " + globalArgs.Trim());

    /// <summary>
    /// Why <paramref name="id"/> is not known to be <paramref name="app"/>, or null when it is: one of its configured ids, or
    /// a package that winget - asked by the caller itself through <paramref name="runWinget"/> - shows under a name the
    /// application's detection rule matches (<see cref="InstalledAppScanner.NameMatches"/>, the rule the ids of a listing are
    /// resolved by). No answer is a refusal.
    /// </summary>
    public static async Task<string?> RefuseAsync(AppPolicy app, string id, string? sourceName, string? globalArgs,
        Func<string, CancellationToken, Task<ProcessRunResult>> runWinget, CancellationToken ct)
    {
        if (IsConfigured(id, app.WingetId)) return null;
        if (!IsValidId(id)) return $"'{WingetProvider.Bound(id, 60)}' is not a winget id";
        const string hint = "; add the id to the application's winget ids (WingetId) if it belongs to it";

        var show = await runWinget(ShowArguments(id, sourceName, globalArgs), ct).ConfigureAwait(false);
        if (!show.Started || show.TimedOut)
            return $"'{id}' is not one of the application's configured winget ids and could not be checked ({(show.TimedOut ? "winget did not answer in time" : show.StartFailure)}){hint}";
        if (ShownName(show.CombinedOutput, id) is not { } name)
            return $"'{id}' is not one of the application's configured winget ids, and winget shows no such package (exit 0x{show.ExitCode:X8}){hint}";
        return InstalledAppScanner.NameMatches(app, name)
            ? null
            : $"'{id}' is not one of the application's configured winget ids, and its name in winget, '{name}', does not match the application's detection rule{hint}";
    }

    private static string Quote(string value) =>
        value.IndexOfAny([' ', '\t', '"']) >= 0 ? "\"" + value.Replace("\"", "\\\"") + "\"" : value;
}
