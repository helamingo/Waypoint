using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebLootFilterTests
{
    [Fact]
    public async Task Download_path_is_limited_to_exported_filter_files_and_editor_actions_are_serialized()
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        string data = Path.Combine(root.Path, "data");
        Directory.CreateDirectory(repo);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(WebOptions.Parse(["--repo", repo, "--data", data, "--listen", "http://127.0.0.1:0"]), new AuditLog(data));
            string export = runtime.LootFilterExportDirectory;
            Directory.CreateDirectory(export);
            string filter = Path.Combine(export, "LocalExile - Test.filter");
            File.WriteAllText(filter, "Show\n\tBaseType == \"Divine Orb\"\n");
            Assert.Equal(Path.GetFullPath(filter), runtime.LootFilterDownloadPath("LocalExile - Test.filter"));
            Assert.Null(runtime.LootFilterDownloadPath(null));
            Assert.Null(runtime.LootFilterDownloadPath(""));
            Assert.Null(runtime.LootFilterDownloadPath("..\\Test.filter"));
            Assert.Null(runtime.LootFilterDownloadPath("../Test.filter"));
            Assert.Null(runtime.LootFilterDownloadPath("sub/Test.filter"));
            Assert.Null(runtime.LootFilterDownloadPath("Test.txt"));
            Assert.Null(runtime.LootFilterDownloadPath("Missing.filter"));
            Assert.Null(runtime.LootFilterDownloadPath(new string('a', 201) + ".filter"));

            Assert.Null(await runtime.LootFilterSoundPathAsync("not-a-sound"));
            await Assert.ThrowsAsync<InvalidDataException>(() => runtime.ImportLootFilterTextAsync("   ", "Empty"));
            await Assert.ThrowsAsync<InvalidDataException>(() => runtime.ImportLootFilterTextAsync(new string('x', 8_000_001), "Huge"));
            Assert.False(Directory.Exists(Path.Combine(data, "loot-filter", "imports")));

            string gameFolder = await runtime.WithLootFilterAsync(editor => Task.FromResult(editor.GameFolder));
            Assert.Equal(Path.GetFullPath(export), Path.GetFullPath(gameFolder));

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = runtime.WithLootFilterAsync(async _ =>
            {
                started.SetResult();
                await release.Task;
                return 1;
            });
            await started.Task;
            bool secondStarted = false;
            var second = runtime.WithLootFilterAsync(_ =>
            {
                secondStarted = true;
                return Task.FromResult(2);
            });
            await Task.Delay(150);
            Assert.False(secondStarted);
            release.SetResult();
            Assert.Equal(1, await first);
            Assert.Equal(2, await second);
            Assert.True(secondStarted);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Custom_sounds_validate_name_size_duplicate_upload_and_delete_with_audit()
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        string data = Path.Combine(root.Path, "data");
        Directory.CreateDirectory(repo);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(WebOptions.Parse(["--repo", repo, "--data", data, "--listen", "http://127.0.0.1:0"]), new AuditLog(data));
            Assert.Null(runtime.LootFilterCustomSoundPath("beep.wav"));
            Assert.Null(runtime.LootFilterCustomSoundPath("../beep.wav"));
            Assert.Null(runtime.LootFilterCustomSoundPath("sub/beep.wav"));
            Assert.Null(runtime.LootFilterCustomSoundPath("beep.ogg"));

            byte[] wav = [.. "RIFF"u8, 0, 0, 0, 0, .. "WAVEfmt "u8, .. new byte[32]];
            await Assert.ThrowsAsync<InvalidDataException>(() => runtime.UploadLootFilterSoundAsync("../beep.wav", new MemoryStream(wav), wav.Length, "admin"));
            await Assert.ThrowsAsync<InvalidDataException>(() => runtime.UploadLootFilterSoundAsync("beep.ogg", new MemoryStream(wav), wav.Length, "admin"));
            await Assert.ThrowsAsync<InvalidDataException>(() => runtime.UploadLootFilterSoundAsync("beep.wav", new MemoryStream(), 0, "admin"));
            await Assert.ThrowsAsync<InvalidDataException>(() => runtime.UploadLootFilterSoundAsync("beep.wav", new MemoryStream(wav), 10_000_001, "admin"));

            string uploaded = await runtime.UploadLootFilterSoundAsync("beep.wav", new MemoryStream(wav), wav.Length, "admin");
            Assert.Equal("Sound beep.wav uploaded.", uploaded);
            string? path = runtime.LootFilterCustomSoundPath("beep.wav");
            Assert.NotNull(path);
            Assert.Equal(wav, File.ReadAllBytes(path!));
            await Assert.ThrowsAsync<InvalidDataException>(() => runtime.UploadLootFilterSoundAsync("beep.wav", new MemoryStream(wav), wav.Length, "admin"));
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "lootfilter:sound-upload" && e.Result == "ok" && e.Detail == "beep.wav" && e.User == "admin");

            string deleted = await runtime.DeleteLootFilterSoundAsync("beep.wav", "admin");
            Assert.Equal("Sound beep.wav deleted.", deleted);
            Assert.False(File.Exists(path));
            Assert.Null(runtime.LootFilterCustomSoundPath("beep.wav"));
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "lootfilter:sound-delete" && e.Result == "ok" && e.Detail == "beep.wav");
            await Assert.ThrowsAsync<InvalidDataException>(() => runtime.DeleteLootFilterSoundAsync("beep.wav", "admin"));
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }
}
