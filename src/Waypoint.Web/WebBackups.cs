using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Launcher.Core;
using Microsoft.Data.Sqlite;

namespace Waypoint.Web;

public sealed record WebBackupUploadResult(bool Ok, string Message, string? BackupId = null);
public sealed record WebBackupDownloadResult(bool Ok, string Message, string? Path = null, string? FileName = null);

/// <summary>Portable backup archive validation/creation. Archives contain backup.json plus one save database set
/// (saves.db, or characters.db with auth.db) at the archive root; nothing else is extracted.</summary>
public static class WebBackupArchive
{
    public const long MaxArchiveBytes = 100_000_000;
    public const long MaxMetadataBytes = 4 * 1024 * 1024;
    public const long MaxDatabaseBytes = 256_000_000;
    public const long MaxTotalUncompressed = 520_000_000;

    static readonly HashSet<string> AllowedEntries = new(StringComparer.Ordinal) { "backup.json", "saves.db", "characters.db", "auth.db" };
    static readonly Regex BackupIdPattern = new(@"\A\d{8}-\d{6}-[0-9a-f]{8}\z", RegexOptions.CultureInvariant);

    public static bool IsBackupId(string? id) => id is not null && BackupIdPattern.IsMatch(id);

    public static void CreateDownloadArchive(string backupDirectory, string destinationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        RestrictFile(destinationPath);
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false);
        var files = new List<string> { Path.Combine(backupDirectory, "backup.json") };
        files.AddRange(BackupCatalog.Files(backupDirectory).Select(name => Path.Combine(backupDirectory, name)).Where(File.Exists));
        if (!File.Exists(files[0]) || files.Count < 2)
            throw new InvalidDataException(L.Text("The selected backup has no database files."));
        foreach (string path in files)
        {
            if (!File.Exists(path) || Redirected(path))
                throw new InvalidDataException(L.Text("The selected backup contains an unexpected file."));
            var entry = zip.CreateEntry(Path.GetFileName(path), CompressionLevel.Optimal);
            using var input = File.OpenRead(path);
            using var target = entry.Open();
            input.CopyTo(target);
        }
    }

    public static WebBackupUploadResult Import(string archivePath, string workRoot, string backupRoot, string repositoryPath, RuntimeSnapshot state)
    {
        if (new FileInfo(archivePath).Length is <= 0 or > MaxArchiveBytes)
            throw new InvalidDataException(L.Text("The backup archive is empty or larger than 100 MB."));
        Directory.CreateDirectory(workRoot);
        string work = Path.Combine(workRoot, "backup-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        RestrictDirectory(work);
        string? staging = null;
        try
        {
            var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                foreach (var entry in zip.Entries)
                {
                    string name = entry.FullName.Replace('\\', '/');
                    if (name.EndsWith("/", StringComparison.Ordinal) && entry.Length == 0) continue;
                    if (name.Contains('/') || !AllowedEntries.Contains(name))
                        throw new InvalidDataException(L.Text("The archive contains an unexpected entry: {0}", name.Length > 80 ? name[..80] : name));
                    if (extracted.ContainsKey(name))
                        throw new InvalidDataException(L.Text("The archive contains duplicate entry: {0}", name));
                    long limit = name == "backup.json" ? MaxMetadataBytes : MaxDatabaseBytes;
                    if (entry.Length > limit)
                        throw new InvalidDataException(L.Text("The archive entry is too large: {0}", name));
                    string destination = Path.Combine(work, name);
                    using var source = entry.Open();
                    using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    var buffer = new byte[81920];
                    long written = 0;
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        written += read;
                        totalBytes += read;
                        if (written > limit || totalBytes > MaxTotalUncompressed)
                            throw new InvalidDataException(L.Text("The archive expands beyond the allowed size."));
                        target.Write(buffer, 0, read);
                    }
                    RestrictFile(destination);
                    extracted[name] = destination;
                }
            }
            if (!extracted.TryGetValue("backup.json", out string? metadataPath))
                throw new InvalidDataException(L.Text("The archive has no backup.json."));
            bool hasSaves = extracted.ContainsKey("saves.db");
            bool hasCharacters = extracted.ContainsKey("characters.db");
            bool hasAuth = extracted.ContainsKey("auth.db");
            if ((hasSaves && (hasCharacters || hasAuth)) || (!hasSaves && !(hasCharacters && hasAuth)))
                throw new InvalidDataException(L.Text("The archive must contain saves.db or both characters.db and auth.db."));
            foreach (string name in hasSaves ? new[] { "saves.db" } : new[] { "characters.db", "auth.db" })
                ValidateSqlite(extracted[name]);
            string metadata = File.ReadAllText(metadataPath, Encoding.UTF8);
            using (var document = JsonDocument.Parse(metadata))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("CreatedUtc", out var created) || created.ValueKind != JsonValueKind.String
                    || !DateTimeOffset.TryParse(created.GetString(), out _))
                    throw new InvalidDataException(L.Text("The backup metadata is invalid."));
            }
            var node = JsonNode.Parse(metadata)?.AsObject() ?? throw new InvalidDataException(L.Text("The backup metadata is invalid."));
            node["SaveDatabase"] = state.SaveDatabase;
            if (!string.IsNullOrWhiteSpace(state.AuthDatabase)) node["AuthDatabase"] = state.AuthDatabase;
            node["Repository"] = repositoryPath;
            File.WriteAllText(metadataPath, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            RestrictFile(metadataPath);

            Directory.CreateDirectory(backupRoot);
            string id;
            do
            {
                id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
                staging = Path.Combine(backupRoot, "." + id + ".tmp");
            } while (Directory.Exists(Path.Combine(backupRoot, id)) || Directory.Exists(staging));
            Directory.CreateDirectory(staging);
            foreach (var pair in extracted)
            {
                string destination = Path.Combine(staging, pair.Key);
                File.Move(pair.Value, destination);
                RestrictFile(destination);
            }
            string final = Path.Combine(backupRoot, id);
            Directory.Move(staging, final);
            staging = null;
            return new(true, L.Text("Backup added to the history."), id);
        }
        finally
        {
            if (staging is not null)
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            try { if (Directory.Exists(work)) Directory.Delete(work, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static void ValidateSqlite(string path)
    {
        try
        {
            using (var headerStream = File.OpenRead(path))
            {
                Span<byte> header = stackalloc byte[16];
                if (headerStream.Length < 16 || headerStream.Read(header) != 16 || !header.SequenceEqual("SQLite format 3\0"u8))
                    throw new InvalidDataException(L.Text("The backup contains an invalid SQLite database."));
            }
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA integrity_check";
            using var reader = command.ExecuteReader();
            if (!reader.Read() || !string.Equals(reader.GetString(0), "ok", StringComparison.Ordinal))
                throw new InvalidDataException(L.Text("The backup contains an invalid SQLite database."));
        }
        catch (SqliteException)
        {
            throw new InvalidDataException(L.Text("The backup contains an invalid SQLite database."));
        }
    }

    static bool Redirected(string path)
    {
        try
        {
            for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    static void RestrictDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void RestrictFile(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

public sealed partial class WebRuntime
{
    public WebBackupDownloadResult PrepareBackupDownload(string backupId, string? actor = null)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        var state = Snapshot;
        if (state is null) return new(false, L.Text("Refresh the checkout first."));
        if (!WebBackupArchive.IsBackupId(backupId)) return new(false, L.Text("Select a backup from this installation."));
        var backup = BackupCatalog.Read(state).FirstOrDefault(b => b.Id == backupId);
        if (backup is null)
        {
            Audit.Write(user, null, "backups:download", "failed", backupId);
            return new(false, L.Text("Select a backup from this installation."));
        }
        string directory = Path.Combine(Options.DataDirectory, "backup-downloads");
        string path = Path.Combine(directory, $"backup-{backupId}-{Guid.NewGuid():N}.zip");
        try
        {
            Directory.CreateDirectory(directory);
            if (!OperatingSystem.IsWindows())
                try { File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            WebBackupArchive.CreateDownloadArchive(backup.Directory, path);
            Audit.Write(user, null, "backups:download", "ok", backupId);
            return new(true, "", path, $"localexile-backup-{backupId}.zip");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            Audit.Write(user, null, "backups:download", "failed", $"{backupId}: {e.Message}");
            return new(false, e.Message);
        }
    }

    public static void DeleteDownloadedFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public async Task<WebBackupUploadResult> UploadBackupArchiveAsync(string archivePath, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (Snapshot is null) await RefreshAsync(cancellation).ConfigureAwait(false);
        var state = Snapshot;
        if (state is null) return new(false, L.Text("Refresh the checkout first."));
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."));
        if (!await EnterAsync(L.Text("Upload backup")).ConfigureAwait(false))
            return new(false, L.Text("Another operation is running."));
        try
        {
            string uploads = Path.Combine(Options.DataDirectory, "uploads");
            var imported = await Task.Run(() => WebBackupArchive.Import(archivePath, uploads, BackupCatalog.DirectoryFor(state), RepoPath, state), CancellationToken.None).ConfigureAwait(false);
            Audit.Write(user, null, "backups:upload", "ok", imported.BackupId ?? "");
            return new(true, L.Text("Backup {0} added to the history.", imported.BackupId), imported.BackupId);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException or ArgumentException or SqliteException)
        {
            Audit.Write(user, null, "backups:upload", "failed", e.Message);
            return new(false, e.Message);
        }
        finally { Leave(); }
    }
}
