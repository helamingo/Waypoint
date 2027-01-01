using System.Text;
using Launcher.Core;
using Launcher.Core.LootFilter;

namespace Waypoint.Web;

public sealed partial class WebRuntime
{
    FilterEditor? _lootFilter;
    HttpClient? _lootFilterHttp;
    readonly SemaphoreSlim _lootFilterGate = new(1, 1);

    public string LootFilterExportDirectory => Path.Combine(Options.DataDirectory, "loot-filter", "export");

    FilterEditor LootFilter()
    {
        if (_lootFilter is not null) return _lootFilter;
        string root = Path.Combine(Options.DataDirectory, "loot-filter");
        Directory.CreateDirectory(Path.Combine(root, "filters"));
        Directory.CreateDirectory(Path.Combine(root, "export"));
        _lootFilterHttp ??= GitHubHttp.CreateClient("Waypoint-Web", TimeSpan.FromMinutes(2));
        _lootFilter = new FilterEditor(() => LootFilterExportDirectory, root, _lootFilterHttp,
            () => IsCheckout && !IsRelease ? RepoPath : null);
        return _lootFilter;
    }

    /// <summary>Runs one loot-filter operation at a time; the editor and its files are not safe for parallel callers.</summary>
    public async Task<T> WithLootFilterAsync<T>(Func<FilterEditor, Task<T>> action, CancellationToken cancellation = default)
    {
        await _lootFilterGate.WaitAsync(cancellation).ConfigureAwait(false);
        try { return await action(LootFilter()).ConfigureAwait(false); }
        finally { _lootFilterGate.Release(); }
    }

    public Task<FilterEditor> OpenLootFilterAsync(string? id = null, CancellationToken cancellation = default) =>
        WithLootFilterAsync(async editor => { await editor.OpenAsync(id, cancellation).ConfigureAwait(false); return editor; }, cancellation);

    public Task<FilterEditor> SetLootFilterStrictnessAsync(string strictness, CancellationToken cancellation = default) =>
        WithLootFilterAsync(async editor => { await editor.SetStrictnessAsync(strictness, cancellation).ConfigureAwait(false); return editor; }, cancellation);

    public Task<FilterEditor> NewLootFilterAsync(bool copy, CancellationToken cancellation = default) =>
        WithLootFilterAsync(async editor => { await editor.NewAsync(copy, cancellation).ConfigureAwait(false); return editor; }, cancellation);

    public Task<FilterEditor> DeleteLootFilterAsync(CancellationToken cancellation = default) =>
        WithLootFilterAsync(async editor => { await editor.DeleteAsync(cancellation).ConfigureAwait(false); return editor; }, cancellation);

    public Task<FilterEditor> RenameLootFilterAsync(string name, CancellationToken cancellation = default) =>
        WithLootFilterAsync(async editor => { await editor.RenameAsync(name).ConfigureAwait(false); return editor; }, cancellation);

    public Task<FilterEditor> SaveLootFilterAsync(CancellationToken cancellation = default) =>
        WithLootFilterAsync(async editor => { await editor.SaveAsync().ConfigureAwait(false); return editor; }, cancellation);

    public Task<FilterEditor> ReadLootFilterSoundsAsync(CancellationToken cancellation = default) =>
        WithLootFilterAsync(async editor => { await editor.ReadSoundsAsync().ConfigureAwait(false); return editor; }, cancellation);

    /// <summary>
    /// Imports a filter file from the browser: a NeverSink-based filter opens as an editable library filter, another is
    /// converted for this game into the export folder. Needs a checkout with the client's item tables.
    /// </summary>
    public async Task<EditorResult> ImportLootFilterTextAsync(string? text, string? name = null, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException(L.Text("The filter text is empty."));
        if (text.Length > 8_000_000) throw new InvalidDataException(L.Text("The filter file is larger than 8 MB."));
        string clean = new((name ?? "").Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.').ToArray());
        clean = Path.GetFileNameWithoutExtension(clean.Trim());
        if (clean.Length == 0) clean = "Imported";
        if (clean.Length > 60) clean = clean[..60];
        string folder = Path.Combine(Options.DataDirectory, "loot-filter", "imports", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, clean + ".filter");
        try
        {
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(false), cancellation).ConfigureAwait(false);
            return await WithLootFilterAsync(editor => editor.ImportAsync(path, convert: false, cancellation), cancellation).ConfigureAwait(false);
        }
        finally
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task<EditorResult> WriteLootFilterAsync()
    {
        await _lootFilterGate.WaitAsync().ConfigureAwait(false);
        try { return await LootFilter().WriteAsync().ConfigureAwait(false); }
        finally { _lootFilterGate.Release(); }
    }

    public async Task<string?> LootFilterSoundPathAsync(string? id, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return await WithLootFilterAsync(editor => editor.SoundAsync(id.Trim()), cancellation).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EditorDrop>> PreviewLootFilterAsync(string preset, int count, int areaLevel, int seed)
    {
        await _lootFilterGate.WaitAsync().ConfigureAwait(false);
        try { return await LootFilter().PreviewAsync(preset, count, areaLevel, seed).ConfigureAwait(false); }
        finally { _lootFilterGate.Release(); }
    }

    public async Task<EditorItem> IdentifyLootFilterItemAsync(string text, int areaLevel)
    {
        await _lootFilterGate.WaitAsync().ConfigureAwait(false);
        try { return await LootFilter().IdentifyAsync(text, areaLevel).ConfigureAwait(false); }
        finally { _lootFilterGate.Release(); }
    }

    /// <summary>The downloaded filter name is limited to a plain .filter file in the export folder.</summary>
    public string? LootFilterDownloadPath(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        if (name.Length > 200 || name != Path.GetFileName(name) || !name.EndsWith(".filter", StringComparison.OrdinalIgnoreCase)) return null;
        string folder = Path.GetFullPath(LootFilterExportDirectory);
        string path = Path.GetFullPath(Path.Combine(folder, name));
        return path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
    }

    /// <summary>A custom sound file is a plain relative .mp3/.wav path inside the export folder.</summary>
    public string? LootFilterCustomSoundPath(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Replace('\\', '/').Trim();
        if (name.Length > 200 || name.StartsWith('/') || name.Contains("..")) return null;
        string[] parts = name.Split('/');
        if (parts.Length == 0 || parts.Any(part => part.Length == 0 || part == "." || part == "..")) return null;
        string extension = Path.GetExtension(name);
        if (!extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)) return null;
        string folder = Path.GetFullPath(LootFilterExportDirectory);
        string path = Path.GetFullPath(Path.Combine(folder, name));
        if (!path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        return path;
    }

    public async Task<string> UploadLootFilterSoundAsync(string? fileName, Stream content, long length, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string name = (fileName ?? "").Trim();
        if (name.Length == 0 || name.Length > 120 || name != Path.GetFileName(name) || name.Contains('/') || name.Contains('\\')
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException(L.Text("Choose a .mp3 or .wav sound file with a simple name."));
        string extension = Path.GetExtension(name);
        if (!extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".wav", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.Text("Only .mp3 and .wav sound files can be uploaded."));
        if (length <= 0) throw new InvalidDataException(L.Text("The sound file is empty."));
        if (length > 10_000_000) throw new InvalidDataException(L.Text("The sound file is larger than 10 MB."));
        Directory.CreateDirectory(LootFilterExportDirectory);
        string path = Path.Combine(LootFilterExportDirectory, name);
        if (File.Exists(path)) throw new InvalidDataException(L.Text("A sound file with this name already exists."));
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await content.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > length || total > 10_000_000) throw new InvalidDataException(L.Text("The sound file is larger than 10 MB."));
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                }
                if (total == 0) throw new InvalidDataException(L.Text("The sound file is empty."));
            }
            File.Move(temp, path, overwrite: false);
            Audit.Write(user, null, "lootfilter:sound-upload", "ok", name);
            return L.Text("Sound {0} uploaded.", name);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Audit.Write(user, null, "lootfilter:sound-upload", "failed", name);
            throw;
        }
    }

    public async Task<string> DeleteLootFilterSoundAsync(string? name, string? actor = null)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string? path = LootFilterCustomSoundPath(name);
        if (path is null) throw new InvalidDataException(L.Text("Choose a sound file from the export folder."));
        string fileName = Path.GetFileName(path);
        try
        {
            File.Delete(path);
            await WithLootFilterAsync(async editor => { await editor.ReadSoundsAsync().ConfigureAwait(false); return true; }).ConfigureAwait(false);
            Audit.Write(user, null, "lootfilter:sound-delete", "ok", fileName);
            return L.Text("Sound {0} deleted.", fileName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Audit.Write(user, null, "lootfilter:sound-delete", "failed", $"{fileName}: {e.Message}");
            throw;
        }
    }
}
