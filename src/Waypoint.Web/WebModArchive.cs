using System.IO.Compression;
using Launcher.Core;

namespace Waypoint.Web;

/// <summary>Safe extraction of a browser-uploaded mod archive into the panel's temporary folder before
/// <see cref="Launcher.Core.ModRepository.StageFolder"/> copies and validates it into a checkout.</summary>
public static class WebModArchive
{
    public const int MaxFiles = 2000;
    public const long MaxBytes = 64L * 1024 * 1024;

    static string Normalize(string name) => name.Replace('\\', '/');

    /// <summary>Extracts <paramref name="zipPath"/> under <paramref name="destination"/> and returns the folder that
    /// represents the mod root (preserving a single top-level archive folder's name as the mod folder).</summary>
    public static string ExtractToFolder(string zipPath, string destination)
    {
        if (!File.Exists(zipPath)) throw new InvalidDataException(L.Text("Choose a mod archive to upload."));
        if (new FileInfo(zipPath).Length > MaxBytes)
            throw new InvalidDataException(L.Text("The uploaded mod archive is larger than 64 MB."));
        using var archive = ZipFile.OpenRead(zipPath);
        var files = new List<(ZipArchiveEntry Entry, string Name)>();
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            string raw = Normalize(entry.FullName);
            if (raw.EndsWith('/') || entry.Name.Length == 0) continue;
            string[] parts = raw.Split('/');
            if (parts.Any(part => part is "" or "." or "..") || raw.Contains(':'))
                throw new InvalidDataException(L.Text("The uploaded mod archive contains an unsafe path, {0}.", raw));
            if (files.Count + 1 > MaxFiles)
                throw new InvalidDataException(L.Text("The uploaded mod archive contains more than {0} files.", MaxFiles));
            total += entry.Length;
            if (total > MaxBytes)
                throw new InvalidDataException(L.Text("The uploaded mod archive is larger than 64 MB."));
            files.Add((entry, raw));
        }
        if (files.Count == 0) throw new InvalidDataException(L.Text("The uploaded mod archive is empty."));

        var split = files.Select(file => file.Name.Split('/')).ToArray();
        string? singleTop = split[0][0];
        if (split.Any(parts => parts.Length < 2 || !parts[0].Equals(singleTop, StringComparison.OrdinalIgnoreCase)))
            singleTop = null;
        string folderName = singleTop ?? Path.GetFileNameWithoutExtension(zipPath);
        if (folderName.Length == 0 || folderName is "." or "..") folderName = "mod";
        string root = Path.Combine(destination, folderName);
        Directory.CreateDirectory(root);
        string rootPrefix = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        foreach (var (entry, name) in files)
        {
            string relative = singleTop is not null ? name[(singleTop!.Length + 1)..] : name;
            string target = Path.GetFullPath(Path.Combine(root, Path.Combine(relative.Split('/'))));
            if (!target.StartsWith(rootPrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException(L.Text("The uploaded mod archive contains an unsafe path, {0}.", name));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: false);
        }
        return root;
    }
}
