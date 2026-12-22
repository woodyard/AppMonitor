using Arkimentum.AppMonitor.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arkimentum.AppMonitor.Inventory;

/// <summary>
/// The installed version of a web-source application as its check reads it: the version of <c>DetectFilePath</c> when that
/// file belongs to the context asked for, else the best match among the context's Uninstall entries.
/// </summary>
internal static class InstalledVersionReader
{
    /// <summary>Reads both sources afresh. Null when neither has a version.</summary>
    public static string? Read(AppPolicy app, ExecutionContextInfo context)
    {
        if (FileVersion(app, context) is { } version) return version;
        var scanner = new InstalledAppScanner(NullLogger<InstalledAppScanner>.Instance);
        var inventory = scanner.Scan(includeMachine: context.IsSystem, includeUsers: !context.IsSystem, onlyUserSid: context.IsSystem ? null : context.UserSid)
            .Where(e => e.Context == context.Context);
        return InstalledAppScanner.Match(app, inventory).FirstOrDefault()?.DisplayVersion;
    }

    /// <summary>The version of <c>DetectFilePath</c>, or null when there is none or the file is the other context's.</summary>
    public static string? FileVersion(AppPolicy app, ExecutionContextInfo context) =>
        FileCounts(app, context.IsSystem, UsersRoot(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            ? InstalledAppScanner.FileVersion(app.DetectFilePath)
            : null;

    /// <summary>
    /// Whether <c>DetectFilePath</c> says anything about an install in this context. With a configured context it always
    /// does. With <c>Context=auto</c> the same file would otherwise be reported once for the computer and once for every
    /// user, so its location decides: a file in a user's profile is that user's install, any other file is the computer's
    /// (the profiles folder's shared folders, such as Public, included). Pure, so the rule is testable.
    /// </summary>
    internal static bool FileCounts(AppPolicy app, bool isSystem, string usersRoot, string ownProfile)
    {
        if (string.IsNullOrWhiteSpace(app.DetectFilePath)) return false;
        if (app.Context != InstallContext.Auto) return true;
        string path;
        try { path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(app.DetectFilePath.Trim())); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return true; }   // the reader finds no file there
        return isSystem ? !IsInAProfile(path, usersRoot) : IsBelow(path, ownProfile);
    }

    private static bool IsInAProfile(string path, string usersRoot)
    {
        if (!IsBelow(path, usersRoot)) return false;
        var folder = path[(usersRoot.TrimEnd('\\').Length + 1)..].Split('\\')[0];
        return !SharedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase);
    }

    private static readonly string[] SharedFolders = ["Public", "Default", "Default User", "All Users"];

    private static bool IsBelow(string path, string folder) =>
        folder.Length > 0 && path.StartsWith(folder.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase);

    /// <summary>The folder with the users' profiles, normally C:\Users: the parent of the Public folder.</summary>
    private static string UsersRoot() =>
        Path.GetDirectoryName(Environment.GetEnvironmentVariable("PUBLIC")?.TrimEnd('\\')) is { Length: > 3 } root
            ? root
            : Path.Combine(Environment.GetEnvironmentVariable("SystemDrive") + "\\", "Users");
}
