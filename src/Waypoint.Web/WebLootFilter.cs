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

    public async Task<EditorResult> WriteLootFilterAsync()
    {
        await _lootFilterGate.WaitAsync().ConfigureAwait(false);
        try { return await LootFilter().WriteAsync().ConfigureAwait(false); }
        finally { _lootFilterGate.Release(); }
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
}
