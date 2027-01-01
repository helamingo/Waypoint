using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Launcher.Core;
using Microsoft.Data.Sqlite;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebBackupArchiveTests
{
    static byte[] Metadata(string saveDatabase = "/old/data/characters.db", string? created = "2026-01-02T03:04:05+00:00")
    {
        var values = new Dictionary<string, object?> { ["SourceBranch"] = "main", ["SaveDatabase"] = saveDatabase };
        if (created is not null) values["CreatedUtc"] = created;
        return JsonSerializer.SerializeToUtf8Bytes(values);
    }

    static byte[] Sqlite(string value)
    {
        string path = Path.Combine(Path.GetTempPath(), "wp-sqlite-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE Test (Value TEXT); INSERT INTO Test VALUES ($value);";
                command.Parameters.AddWithValue("$value", value);
                command.ExecuteNonQuery();
            }
            return File.ReadAllBytes(path);
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    static string Zip(string directory, params (string Name, byte[] Data)[] entries)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "backup-" + Guid.NewGuid().ToString("N") + ".zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, data) in entries)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using var stream = entry.Open();
            stream.Write(data);
        }
        return path;
    }

    static RuntimeSnapshot State(string repo) =>
        new(repo, "profile", Path.Combine(repo, "data", "characters.db"), "", "main", "", [], [], [], AuthDatabase: Path.Combine(repo, "data", "auth.db"));

    [Fact]
    public void Imports_valid_archive_rewrites_metadata_and_keeps_database_files()
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        string uploads = Path.Combine(root.Path, "uploads");
        string backupsParent = Path.Combine(root.Path, "backups");
        Directory.CreateDirectory(backupsParent);
        var state = State(repo);
        string previousBackups = SettingsStore.BackupsDirectory;
        SettingsStore.BackupsDirectory = backupsParent;
        try
        {
            string zip = Zip(Path.Combine(root.Path, "input"),
                ("backup.json", Metadata()),
                ("characters.db", Sqlite("chars")),
                ("auth.db", Sqlite("accounts")));
            string backupRoot = BackupCatalog.DirectoryFor(state);
            var result = WebBackupArchive.Import(zip, uploads, backupRoot, repo, state);
            Assert.True(result.Ok, result.Message);
            Assert.True(WebBackupArchive.IsBackupId(result.BackupId));
            string folder = Path.Combine(backupRoot, result.BackupId!);
            Assert.True(File.Exists(Path.Combine(folder, "backup.json")));
            Assert.True(File.Exists(Path.Combine(folder, "characters.db")));
            Assert.True(File.Exists(Path.Combine(folder, "auth.db")));
            Assert.False(File.Exists(Path.Combine(folder, "saves.db")));
            using var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "backup.json")));
            Assert.Equal(state.SaveDatabase, metadata.RootElement.GetProperty("SaveDatabase").GetString());
            Assert.Equal(state.AuthDatabase, metadata.RootElement.GetProperty("AuthDatabase").GetString());
            Assert.Equal(repo, metadata.RootElement.GetProperty("Repository").GetString());
            var listed = BackupCatalog.Read(state);
            var entry = Assert.Single(listed, b => b.Id == result.BackupId);
            Assert.True(entry.HasModChoices == false);
        }
        finally { SettingsStore.BackupsDirectory = previousBackups; }
    }

    [Fact]
    public void Creates_download_archive_and_reimports_it()
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        var state = State(repo);
        string previousBackups = SettingsStore.BackupsDirectory;
        SettingsStore.BackupsDirectory = Path.Combine(root.Path, "backups");
        try
        {
            string backupRoot = BackupCatalog.DirectoryFor(state);
            string id = "20260102-030405-abcdef12";
            string folder = Path.Combine(backupRoot, id);
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "backup.json"), Metadata(state.SaveDatabase));
            File.WriteAllBytes(Path.Combine(folder, "characters.db"), Sqlite("chars"));
            File.WriteAllBytes(Path.Combine(folder, "auth.db"), Sqlite("accounts"));
            string archive = Path.Combine(root.Path, "download.zip");
            WebBackupArchive.CreateDownloadArchive(folder, archive);
            using (var zip = ZipFile.OpenRead(archive))
                Assert.Equal(["auth.db", "backup.json", "characters.db"], zip.Entries.Select(e => e.FullName).Order().ToArray());
            var imported = WebBackupArchive.Import(archive, Path.Combine(root.Path, "uploads"), backupRoot, repo, state);
            Assert.True(imported.Ok, imported.Message);
            Assert.NotEqual(id, imported.BackupId);
            Assert.Equal(2, BackupCatalog.Read(state).Length);
        }
        finally { SettingsStore.BackupsDirectory = previousBackups; }
    }

    [Theory]
    [InlineData("unexpected")]
    [InlineData("missing-metadata")]
    [InlineData("missing-auth")]
    [InlineData("mixed-layout")]
    [InlineData("bad-sqlite")]
    [InlineData("bad-metadata")]
    public void Rejects_invalid_archives(string kind)
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        string uploads = Path.Combine(root.Path, "uploads");
        string backupRoot = Path.Combine(root.Path, "backups", "key");
        var state = State(repo);
        var entries = kind switch
        {
            "unexpected" => new[] { ("backup.json", Metadata()), ("characters.db", Sqlite("c")), ("auth.db", Sqlite("a")), ("../evil.txt", Encoding.UTF8.GetBytes("x")) },
            "missing-metadata" => new[] { ("characters.db", Sqlite("c")), ("auth.db", Sqlite("a")) },
            "missing-auth" => new[] { ("backup.json", Metadata()), ("characters.db", Sqlite("c")) },
            "mixed-layout" => new[] { ("backup.json", Metadata()), ("saves.db", Sqlite("s")), ("characters.db", Sqlite("c")), ("auth.db", Sqlite("a")) },
            "bad-sqlite" => new[] { ("backup.json", Metadata()), ("saves.db", Encoding.UTF8.GetBytes("not a sqlite database at all")) },
            "bad-metadata" => new[] { ("backup.json", Metadata(created: null)), ("saves.db", Sqlite("s")) },
            _ => throw new InvalidOperationException(),
        };
        string zip = Zip(Path.Combine(root.Path, "input"), entries);
        Assert.Throws<InvalidDataException>(() => WebBackupArchive.Import(zip, uploads, backupRoot, repo, state));
        Assert.False(Directory.Exists(backupRoot) && Directory.EnumerateDirectories(backupRoot).Any());
        Assert.False(Directory.Exists(uploads) && Directory.EnumerateDirectories(uploads).Any());
    }
}
