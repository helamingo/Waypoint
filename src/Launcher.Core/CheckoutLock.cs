using System.Security.Cryptography;
using System.Text;

namespace Launcher.Core;

/// <summary>Cross-process lock for mutating one LocalExile checkout, shared by desktop Waypoint and Waypoint Web.
/// The lock is a private file in the temp directory named by a hash of the normalized checkout path; a stale file
/// left after a crash does not block the next owner. Read-only inspection does not take it.</summary>
public sealed class CheckoutLock : IDisposable
{
    readonly FileStream _stream;

    CheckoutLock(FileStream stream) => _stream = stream;

    public static CheckoutLock? TryAcquire(string checkout)
    {
        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(checkout));
            if (OperatingSystem.IsWindows()) full = full.ToLowerInvariant();
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)));
            string directory = Path.Combine(Path.GetTempPath(), "waypoint-locks");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, id + ".lock");
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            return new CheckoutLock(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public void Dispose() => _stream.Dispose();
}
