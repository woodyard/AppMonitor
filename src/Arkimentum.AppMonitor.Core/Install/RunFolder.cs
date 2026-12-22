using System.Security.Cryptography;
using System.Text;

namespace Arkimentum.AppMonitor.Install;

/// <summary>
/// A folder for the files of one run (a downloaded installer, a script), with a random name under one of the agent's own
/// folders, deleted with everything in it when the run is over. What a run is about to start is created new in it and then
/// held open for reading (<see cref="OpenVerifiedAsync"/>), so the file that was checked is the file that runs.
/// </summary>
internal sealed class RunFolder : IDisposable
{
    /// <summary>How old a leftover must be before <see cref="RemoveLeftovers"/> takes it: longer than any run may last.</summary>
    internal static readonly TimeSpan LeftoverAge = TimeSpan.FromDays(1);

    private RunFolder(string fullPath) => FullPath = fullPath;

    public string FullPath { get; }

    /// <summary>Creates <paramref name="parent"/> when needed and a new, empty folder with a random name in it.</summary>
    public static RunFolder Create(string parent)
    {
        var path = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException($"'{path}' already exists.");
        Directory.CreateDirectory(path);
        return new RunFolder(path);
    }

    /// <summary>Writes a new text file (UTF-8) into the folder and returns it held open as by <see cref="OpenVerifiedAsync"/>.</summary>
    public async Task<FileStream> WriteFileAsync(string fileName, string content, CancellationToken ct)
    {
        var path = Path.Combine(FullPath, fileName);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        return await OpenVerifiedAsync(path, SHA256.HashData(bytes), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens <paramref name="path"/> for reading and checks that its content has the SHA-256 it was written with. While the
    /// returned stream is open the file can be read and executed, but not written, replaced or deleted. Throws an
    /// <see cref="IOException"/> when the content is another.
    /// </summary>
    public static async Task<FileStream> OpenVerifiedAsync(string path, ReadOnlyMemory<byte> sha256, CancellationToken ct)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        try
        {
            var actual = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            if (!actual.AsSpan().SequenceEqual(sha256.Span))
                throw new IOException($"'{path}' changed after it was written.");
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Deletes what earlier runs left in <paramref name="parent"/> (a file still in use, an agent that ended in between):
    /// run folders, and the entries <paramref name="alsoOurs"/> accepts, in both cases only when they are older than
    /// <see cref="LeftoverAge"/>. Never throws; what cannot be deleted waits for the next time.
    /// </summary>
    public static void RemoveLeftovers(string parent, Func<FileSystemInfo, bool> alsoOurs, DateTime? nowUtc = null)
    {
        var before = (nowUtc ?? DateTime.UtcNow) - LeftoverAge;
        FileSystemInfo[] entries;
        try { entries = new DirectoryInfo(parent).GetFileSystemInfos(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return; }
        foreach (var entry in entries)
        {
            try
            {
                if (entry.LastWriteTimeUtc > before || entry.CreationTimeUtc > before) continue;
                if (!(entry is DirectoryInfo && Guid.TryParseExact(entry.Name, "N", out _)) && !alsoOurs(entry)) continue;
                if (entry is DirectoryInfo directory) directory.Delete(recursive: true);
                else entry.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(FullPath, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still in use: RemoveLeftovers takes it later */ }
    }
}
