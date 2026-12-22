using System.Security.AccessControl;

namespace Arkimentum.AppMonitor.Security;

/// <summary>
/// Replaces a file as a whole: the content goes to a new temporary file next to it, which is then moved over the old one.
/// The temporary name is random and must not exist yet, so a file left there by anything else is never written into and
/// never becomes the real one.
/// </summary>
public static class AtomicFile
{
    /// <param name="security">Access rules the file has from the moment it is created, before any content is in it; null = those of its folder.</param>
    public static void Write(string path, byte[] content, FileSecurity? security = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var created = false;
        try
        {
            using (var stream = security is null
                       ? new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                       : new FileInfo(temporary).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security))
            {
                created = true;
                stream.Write(content);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            if (created) { try { File.Delete(temporary); } catch { /* the original error matters */ } }
            throw;
        }
    }
}
