using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using Launcher.Core;

namespace Waypoint.Web.Pages;

public partial class Crafter
{
    static readonly string[] Influences = ["shaper", "elder", "crusader", "redeemer", "hunter", "warlord"];
    static readonly string[] ItemStates = ["corrupted", "mirrored", "split", "synthesised", .. Influences];

    sealed record ModKindChoice(string Label, string Pool, string Section, Func<CraftMod, bool> Filter, string Source = "",
        CraftEnchanting? Method = null, string Key = "");
    sealed record ModChoiceRow(CraftMod Mod, string Text, string Detail, string Tier, string Section, int PoolId, string SearchText,
        CraftEnchanting? Method = null, CraftPassive? Passive = null, double Opacity = 1d);
    sealed record PendingGive(string Spec, string Summary, string Token);
    sealed record PendingDelete(WebCraftedStore Store, string Key, string Label, string Token);

    static readonly string[] GemFilterKeys = ["all", "skill", "support", "transfigured", "vaal", "awakened", "exceptional", "trarthan"];

    WebCrafterStatus? _status;
    CrafterCatalog? _catalog;
    CrafterLanguage? _display;
    Dictionary<string, CraftBase> _basesById = new(StringComparer.Ordinal);
    IReadOnlyList<string> _uniqueClasses = [];
    IReadOnlyList<string> _itemClasses = [];
    IReadOnlyList<CraftedItem> _savedUniques = [];
    IReadOnlyList<CraftedItem> _savedItems = [];
    IReadOnlyList<CraftedItem> _savedGems = [];
    CraftedItem? _savedSelected;
    bool _started;
    bool _loading;
    bool _giving;
    bool _hasCustomTranslations;
    bool _importingTranslations;
    string? _translationError;
    string? _error;
    string? _message;
    bool _messageOk;
    string _tab = "unique";

    // Unique crafter state
    string _uniqueSearch = "";
    string _uniqueClass = "";
    string _corruptionSearch = "";
    string _uniqueMethodSearch = "";
    int _uniqueMethodIndex;
    CraftUnique? _unique;
    CraftedItem _uniqueItem = new();
    string _mode = "none";
    string? _corruptionId;

    // Item crafter state
    string _itemClass = "";
    string _itemSearch = "";
    string _modSearch = "";
    CraftBase? _base;
    CraftedItem _item = new();
    int _modKindIndex;
    bool _bestTiers = true;
    bool _anyLevel;
    uint? _nameFirst;
    uint? _nameSecond;
    string _rowsKey = "";
    IReadOnlyList<ModChoiceRow> _rows = [];

    // Gem crafter state
    string _gemKind = "all";
    string _gemSearch = "";
    string _gemImbueSearch = "";
    string _gemSavedSearch = "";
    string _gemPane = "gems";
    CraftGem? _gem;
    CraftedItem _gemItem = new();
    bool _pendingReset;

    PendingGive? _pendingGive;
    PendingDelete? _pendingDelete;

    // Clipboard item import state
    bool _showImport;
    string _importText = "";
    ImportedItem? _importRead;
    string? _importError;
    string _importSummary = "";
    bool _importOk;
    IReadOnlyList<ImportLine> _importLines = [];

    // Saved items and clipboard import operations reuse PendingDelete for the delete confirmation.
    static string DeleteKey(WebCraftedStore store, string key) => $"{store}|{key}";

    string SavedTitle(CraftedItem saved, bool unique)
    {
        if (!string.IsNullOrWhiteSpace(saved.Label)) return saved.Label;
        if (unique) return saved.Foulborn ? L.Text("Foulborn {0}", saved.Unique ?? saved.Base) : saved.Unique ?? BaseNameOf(saved.Base);
        return BaseNameOf(saved.Base);
    }

    string SavedDetail(CraftedItem saved)
    {
        string when = saved.Saved == default ? "" : $" · {saved.Saved.ToLocalTime():g}";
        return $"{RarityName(saved.Rarity)} · {L.Text("item level {0}", saved.ItemLevel)}{when}";
    }

    void OpenSaved(CraftedItem saved, bool unique)
    {
        if (_catalog is null) return;
        _message = null;
        _pendingGive = null;
        _pendingDelete = null;
        _pendingReset = false;
        if (unique)
        {
            var match = _catalog.Uniques.FirstOrDefault(u => u.Name == saved.Unique && u.Base == saved.Base);
            if (match is null)
            {
                Fail(L.Text("The unique is no longer in this Gateway catalog."));
                return;
            }
            _unique = match;
            _uniqueItem = saved.Copy();
            _uniqueItem.Key = saved.Key;
            _mode = _uniqueItem.UniqueMode is "vaal" or "volatile" ? _uniqueItem.UniqueMode : "none";
            if (_mode == "volatile" && !match.Volatile) _mode = "none";
            _uniqueItem.UniqueMode = _mode;
            _corruptionId = _mode == "vaal" ? FindChosenCorruption(match, _uniqueItem) : null;
            _corruptionSearch = "";
            _uniqueMethodSearch = "";
            _uniqueMethodIndex = 0;
            _tab = "unique";
        }
        else
        {
            if (!_basesById.TryGetValue(saved.Base, out var b))
            {
                Fail(L.Text("The base is no longer in this Gateway catalog."));
                return;
            }
            _base = b;
            _item = saved.Copy();
            _item.Key = saved.Key;
            _nameFirst = _item.Name is [var a, _] ? a : null;
            _nameSecond = _item.Name is [_, var c] ? c : null;
            _modKindIndex = 0;
            _rowsKey = "";
            _showImport = false;
            _tab = "item";
        }
        _savedSelected = saved;
    }

    string? FindChosenCorruption(CraftUnique unique, CraftedItem item)
    {
        int trailingStart = UniqueCrafting.TrailingModStartIndex(unique, item.Mods, item.ItemLevel, _catalog?.Mods);
        return item.Mods.Skip(trailingStart).FirstOrDefault(m => m.Section == "implicit") is { Id.Length: > 0 } mod
            ? mod.Id : null;
    }

    void NewItem()
    {
        if (_base is null) return;
        _item = new CraftedItem { Base = _base.Id, Rarity = "rare", ItemLevel = 84 };
        _nameFirst = null;
        _nameSecond = null;
        _pendingGive = null;
        _savedSelected = null;
        SetBase(_base);
    }

    void ReloadDisplay()
    {
        if (_catalog is not null)
        {
            try
            {
                _display = CrafterLanguage.Load(_catalog, L.Current.Language, SettingsStore.DataDirectory, out string? translationError);
                _translationError = translationError;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
                or System.Text.Json.JsonException or ArgumentException or FormatException or KeyNotFoundException)
            {
                _display = null;
                _translationError = e.Message;
            }
            _rowsKey = "";
        }
        _hasCustomTranslations = Runtime.HasCustomCrafterTranslations(L.Current.Language);
    }

    async Task ImportCatalogTranslationsAsync(InputFileChangeEventArgs args)
    {
        if (_importingTranslations) return;
        _message = null;
        _pendingGive = null;
        if (args.File.Size > 64L * 1024 * 1024)
        {
            Fail(L.Text("The translation file exceeds Waypoint's 64 MB limit."));
            return;
        }
        _importingTranslations = true;
        try
        {
            await using var stream = args.File.OpenReadStream(64L * 1024 * 1024);
            var result = await Runtime.ImportCrafterTranslationsAsync(stream, L.Current.Language, await User() ?? "");
            _messageOk = result?.Ok == true;
            _message = result?.Message ?? L.Text("Another operation is running.");
            if (result?.Ok == true) ReloadDisplay();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or ArgumentException or TaskCanceledException or NotSupportedException)
        {
            Fail(e.Message);
        }
        finally { _importingTranslations = false; }
    }

    async Task ResetCatalogTranslationsAsync()
    {
        if (_importingTranslations) return;
        _message = null;
        _pendingGive = null;
        _importingTranslations = true;
        try
        {
            var result = await Runtime.RemoveCrafterTranslationsAsync(L.Current.Language, await User() ?? "");
            _messageOk = result?.Ok == true;
            _message = result?.Message ?? L.Text("Another operation is running.");
            if (result?.Ok == true) ReloadDisplay();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _importingTranslations = false; }
    }

    async Task SaveCurrentAsync(WebCraftedStore store)
    {
        _message = null;
        _pendingDelete = null;
        _pendingReset = false;
        if (store == WebCraftedStore.Unique && _unique is null) return;
        if (store == WebCraftedStore.Item && _base is null) return;
        if (store == WebCraftedStore.Gem)
        {
            if (_gem is null) return;
            DropStaleImbue(_gemItem);
        }
        var item = store switch
        {
            WebCraftedStore.Unique => _uniqueItem,
            WebCraftedStore.Gem => _gemItem,
            _ => _item,
        };
        var result = await Runtime.SaveCraftedItemAsync(item, store, await User() ?? "");
        _messageOk = result?.Ok == true;
        _message = result?.Message ?? L.Text("Another operation is running.");
        if (result?.Ok == true)
        {
            _savedSelected = item;
            await LoadSavedAsync();
        }
    }

    async Task RequestDeleteSavedAsync(CraftedItem saved, WebCraftedStore store)
    {
        _pendingGive = null;
        _pendingReset = false;
        _message = null;
        string user = await User() ?? "";
        string label = store == WebCraftedStore.Gem ? SavedGemTitle(saved) : SavedTitle(saved, store == WebCraftedStore.Unique);
        string key = DeleteKey(store, saved.Key);
        string token = Confirmations.Create("item:delete", key, user);
        _pendingDelete = new PendingDelete(store, saved.Key, label, token);
    }

    void CancelDeleteSaved()
    {
        _pendingDelete = null;
        _message = null;
    }

    async Task ConfirmDeleteSavedAsync()
    {
        if (_pendingDelete is not { } pending) return;
        _pendingDelete = null;
        string user = await User() ?? "";
        if (!Confirmations.Consume(pending.Token, "item:delete", DeleteKey(pending.Store, pending.Key), user))
        {
            Fail(L.Text("The confirmation expired or belongs to another session. Request it again."));
            return;
        }
        var result = await Runtime.DeleteCraftedItemAsync(pending.Store, pending.Key, user);
        _messageOk = result?.Ok == true;
        _message = result?.Message ?? L.Text("Another operation is running.");
        if (result?.Ok == true)
        {
            if (_savedSelected?.Key == pending.Key) _savedSelected = null;
            if (pending.Store == WebCraftedStore.Gem && _gemItem.Key == pending.Key)
                _gemItem.Key = Guid.NewGuid().ToString("N");
            await LoadSavedAsync();
        }
    }

    // ---------------------------------------------------------------------
    // Gem crafter

    CraftGem? FindGem(CraftedItem item) =>
        _catalog?.Gems.FirstOrDefault(g => g.Id == item.Base && g.Variant == (item.Gem?.Variant ?? 0));

    string SavedGemTitle(CraftedItem saved)
    {
        if (!string.IsNullOrWhiteSpace(saved.Label)) return saved.Label;
        return FindGem(saved)?.Name ?? saved.Base;
    }

    string SavedGemDetail(CraftedItem saved)
    {
        var gem = FindGem(saved);
        string gemName = gem?.Name ?? saved.Base;
        var parts = new List<string>
        {
            gemName,
            L.Text("Level {0}", saved.Gem?.Level ?? 1),
            saved.Quality > 0 ? L.Text("Quality +{0}%", saved.Quality) : "",
            GemCrafting.IsCorrupted(saved) ? L.Text("Corrupted") : "",
            GemCrafting.HasState(saved, "mirrored") ? L.Text("Mirrored") : "",
            string.IsNullOrWhiteSpace(saved.Gem?.Imbued) || gem?.Support == true ? "" : L.Text("Imbued"),
            saved.Saved.ToLocalTime().ToString("g", L.Current.Culture),
        };
        return string.Join(" · ", parts.Where(s => s.Length > 0));
    }

    string KindLabel(CraftGem gem) => gem.Kind switch
    {
        "ordinary" when GemCrafting.IsTrarthan(gem) => L.Text("Trarthan gem"),
        "ordinary" => gem.Support ? L.Text("Support gem") : L.Text("Skill gem"),
        "transfigured" => L.Text("Transfigured gem"),
        "vaal" => L.Text("Vaal gem"),
        "awakened" => L.Text("Awakened gem"),
        "exceptional" => L.Text("Exceptional gem"),
        "trarthan" => L.Text("Trarthan gem"),
        _ => gem.Kind,
    };

    static string GemFilterLabel(string filter) => filter switch
    {
        "skill" => L.Text("Skill gems"),
        "support" => L.Text("Support gems"),
        "transfigured" => L.Text("Transfigured"),
        "vaal" => L.Text("Vaal"),
        "awakened" => L.Text("Awakened"),
        "exceptional" => L.Text("Exceptional"),
        "trarthan" => L.Text("Trarthan gems"),
        _ => L.Text("All gems"),
    };

    static string GemColorStyle(string colour) => colour switch
    {
        "red" => "color:#E05A4F",
        "green" => "color:#5FBF5F",
        "blue" => "color:#5F8FE0",
        "white" => "color:#D8D8D8",
        _ => "",
    };

    string GemDetail(CraftGem gem) => $"{KindLabel(gem)} · {L.Text("Level {0}", gem.MaxLevel)}";

    IReadOnlyList<CraftGem> FilteredGems
    {
        get
        {
            if (_catalog is null) return [];
            string search = _gemSearch.Trim();
            return [.. _catalog.Gems
                .Where(g => GemCrafting.Matches(g, _gemKind, search, g.Name))
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Variant)];
        }
    }

    IReadOnlyList<CraftGem> ImbueSupports
    {
        get
        {
            if (_catalog is null || _gem is { Support: true }) return [];
            string search = _gemImbueSearch.Trim();
            return [.. _catalog.Gems
                .Where(g => g.Imbues && g.Support && GemCrafting.Matches(g, "all", search, g.Name))
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Variant)];
        }
    }

    string ImbueHint => _gem is { Support: true }
        ? L.Text("Only skill gems can be imbued: choose a skill gem on the left to add a support.")
        : _catalog?.Gems.Any(g => g.Imbues && g.Support) != true
            ? L.Text("This Gateway lists no imbued supports: update LocalExile to imbue a gem.")
            : L.Text("A skill gem can have one imbued support. It counts as a level 1 support for this gem, for every skill linked to it in the same item and for a skill the item grants, and does nothing if it cannot support the skill.");

    IReadOnlyList<CraftedItem> FilteredSavedGems
    {
        get
        {
            string search = _gemSavedSearch.Trim();
            if (search.Length == 0) return _savedGems;
            return [.. _savedGems.Where(saved =>
                SavedGemTitle(saved).Contains(search, StringComparison.OrdinalIgnoreCase)
                || SavedGemDetail(saved).Contains(search, StringComparison.OrdinalIgnoreCase))];
        }
    }

    CraftGem? ImbuedGem(CraftedItem item) =>
        item.Gem?.Imbued is { } id && _catalog is not null
            ? _catalog.Gems.FirstOrDefault(g => g.Id == id && g.Imbues && g.Support)
            : null;

    void DropStaleImbue(CraftedItem item)
    {
        if (item.Gem is { Imbued: not null } blank && string.IsNullOrWhiteSpace(blank.Imbued)) blank.Imbued = null;
        if (_catalog is not null && item.Gem?.Imbued is { } id && !_catalog.Gems.Any(g => g.Id == id && g.Imbues && g.Support))
        {
            item.Gem.Imbued = null;
            _messageOk = false;
            _message = L.Text("The imbued support is not offered by this Gateway: it was removed from the item.");
        }
    }

    void OpenGem(CraftGem gem, CraftedItem? saved)
    {
        _gem = gem;
        _message = null;
        _pendingGive = null;
        _pendingDelete = null;
        _pendingReset = false;
        if (saved is null)
        {
            _gemItem = new CraftedItem
            {
                Base = gem.Id,
                Rarity = "normal",
                Quality = GemCrafting.Quality,
                Gem = new CraftedGem { Level = gem.MaxLevel, Variant = gem.Variant },
            };
            _savedSelected = null;
        }
        else
        {
            _gemItem = saved.Copy();
            _gemItem.Key = saved.Key;
            _savedSelected = saved;
        }
        GemCrafting.Fit(gem, _gemItem);
        DropStaleImbue(_gemItem);
    }

    void OpenSavedGem(CraftedItem saved)
    {
        if (_catalog is null) return;
        var gem = FindGem(saved);
        if (gem is null)
        {
            Fail(string.IsNullOrWhiteSpace(saved.Base) ? L.Text("This saved item names no gem.") : L.Text("This Gateway has no gem {0}", saved.Base));
            return;
        }
        OpenGem(gem, saved);
        _tab = "gem";
    }

    void NewGemSelection(CraftGem gem)
    {
        if (_gem is { } current && current.Id == gem.Id && current.Variant == gem.Variant) return;
        OpenGem(gem, null);
    }

    void SetGemPane(string pane)
    {
        _gemPane = pane;
        _pendingGive = null;
        _pendingReset = false;
    }

    void AddImbue(CraftGem support)
    {
        if (_gem is null) { Fail(L.Text("Choose a gem on the left")); return; }
        if (_gem.Support || _gemItem.Gem is null || !support.Support || !support.Imbues) return;
        _gemItem.Gem.Imbued = support.Id;
        _pendingGive = null;
        _messageOk = true;
        _message = L.Text("Imbued {0} on {1}", support.Name, _gem.Name);
    }

    void RemoveImbue()
    {
        if (_gemItem.Gem is null) return;
        _gemItem.Gem.Imbued = null;
        _pendingGive = null;
    }

    void SetGemLevel(ChangeEventArgs e)
    {
        if (_gem is null || _gemItem.Gem is null || ParseInt(e.Value) is not int value) return;
        int max = Math.Max(Math.Max(1, _gem.MaxLevel), _gem.CorruptedLevel);
        _gemItem.Gem.Level = Math.Clamp(value, 1, max);
        GemCrafting.Fit(_gem, _gemItem);
        _pendingGive = null;
    }

    void SetGemQuality(ChangeEventArgs e)
    {
        if (_gem is null || ParseInt(e.Value) is not int value) return;
        _gemItem.Quality = Math.Clamp(value, 0, GemCrafting.CorruptedQuality);
        GemCrafting.Fit(_gem, _gemItem);
        _pendingGive = null;
    }

    void SetGemCorrupted(bool on)
    {
        if (_gem is null) return;
        if (on) { if (!GemCrafting.IsCorrupted(_gemItem)) _gemItem.States.Add("corrupted"); }
        else GemCrafting.Uncorrupt(_gem, _gemItem);
        _pendingGive = null;
    }

    void SetGemMirrored(bool on)
    {
        if (on) { if (!GemCrafting.HasState(_gemItem, "mirrored")) _gemItem.States.Add("mirrored"); }
        else _gemItem.States.RemoveAll(s => string.Equals(s, "mirrored", StringComparison.OrdinalIgnoreCase));
        _pendingGive = null;
    }

    List<string> GemRequirements(CraftGem gem, int level)
    {
        if (gem.Requirements.Count == 0) return [];
        string[] names = [L.Text("Level"), L.Text("Str"), L.Text("Dex"), L.Text("Int")];
        var at = gem.Requirements[Math.Clamp(level - 1, 0, gem.Requirements.Count - 1)].Take(names.Length).ToArray();
        return [.. at.Select((value, i) => value > 0 ? $"{names[i]} {value}" : null).OfType<string>()];
    }

    string GemSummary() => _gem is null ? ""
        : L.Text("{0} (gem, level {1}, {2}% quality)", _gem.Name, _gemItem.Gem?.Level ?? 1, _gemItem.Quality);

    bool GemIsUnsaved()
    {
        if (_gem is null) return false;
        var saved = _savedGems.FirstOrDefault(i => i.Key == _gemItem.Key)?.Copy();
        if (saved is not null) GemCrafting.Fit(_gem, saved);
        return saved is null || saved.Spec() != _gemItem.Spec() || saved.Label != _gemItem.Label;
    }

    void RequestResetGem()
    {
        _pendingGive = null;
        _pendingDelete = null;
        _message = null;
        if (!GemIsUnsaved())
        {
            ResetGem();
            return;
        }
        _pendingReset = true;
    }

    void CancelResetGem()
    {
        _pendingReset = false;
        _message = null;
    }

    void ConfirmResetGem()
    {
        _pendingReset = false;
        ResetGem();
    }

    void ResetGem()
    {
        _gemSearch = "";
        _gemImbueSearch = "";
        _gemSavedSearch = "";
        _gemKind = "all";
        _gemPane = "gems";
        _gem = null;
        _gemItem = new CraftedItem();
        _savedSelected = null;
        _pendingGive = null;
        _messageOk = true;
        _message = L.Text("The gem crafter is reset: choose a gem.");
    }

    void ToggleImport()
    {
        _showImport = !_showImport;
        _pendingGive = null;
        _message = null;
        if (_showImport)
        {
            _importRead = null;
            _importError = null;
            _importLines = [];
            _importSummary = "";
        }
    }

    async Task PasteImportFromClipboardAsync()
    {
        _message = null;
        try
        {
            string? text = await JS.InvokeAsync<string?>("waypointReadClipboard");
            if (string.IsNullOrWhiteSpace(text))
            {
                Fail(L.Text("Could not read the clipboard. Paste the item text manually."));
                return;
            }
            _importText = text;
            PreviewImport();
        }
        catch (Exception e) when (e is JSException or InvalidOperationException or TaskCanceledException)
        {
            Fail(L.Text("Could not read the clipboard. Paste the item text manually."));
        }
    }

    void PreviewImport()
    {
        if (_catalog is null) return;
        _message = null;
        _importRead = null;
        _importError = null;
        _importLines = [];
        _importSummary = "";
        _importOk = false;
        string text = _importText;
        if (text.Trim().Length == 0)
        {
            _importError = L.Text("Paste the item's text above.");
            return;
        }
        try
        {
            _importRead = ItemImport.Read(text, _catalog);
            _importLines = _importRead.Lines;
            int left = _importRead.Unmatched.Count;
            _importOk = true;
            _importSummary = left == 0
                ? L.Text("{0}: {1} modifiers, every line found.", _importRead.Name, _importRead.Item.Mods.Count)
                : L.Text("{0}: {1} modifiers. {2} lines are left out (red): the crafter has no modifier worded so.", _importRead.Name, _importRead.Item.Mods.Count, left);
        }
        catch (ImportException e)
        {
            _importError = e.Message;
            var source = text.ReplaceLineEndings("\n").Split('\n');
            _importLines = [.. Enumerable.Range(0, source.Length).Where(i => source[i].Trim().Length > 0)
                .Select(i => new ImportLine(i, source[i].TrimEnd(), i == e.Line ? ImportStatus.Unmatched : ImportStatus.Skipped,
                    i == e.Line ? e.Message : ""))];
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            _importError = e.Message;
        }
    }

    void AddImported()
    {
        if (_catalog is null || _importRead is null) return;
        var imported = _importRead.Item;
        if (!_basesById.TryGetValue(imported.Base, out var b))
        {
            Fail(L.Text("This Gateway has no base for \"{0}\".", imported.Base));
            return;
        }
        _base = b;
        _item = imported.Copy();
        _item.Key = Guid.NewGuid().ToString("N");
        _nameFirst = _item.Name is [var a, _] ? a : null;
        _nameSecond = _item.Name is [_, var c] ? c : null;
        _modKindIndex = 0;
        _rowsKey = "";
        _tab = "item";
        _showImport = false;
        _pendingGive = null;
        _savedSelected = null;
        _messageOk = true;
        _message = L.Text("Imported {0} with {1} modifiers; {2} lines were left out. Save keeps it in the list.",
            _importRead.Name, _item.Mods.Count, _importRead.Unmatched.Count);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || _started) return;
        _started = true;
        await LoadAsync();
        StateHasChanged();
    }

    async Task LoadAsync(bool refresh = false)
    {
        if (_loading) return;
        _loading = true;
        _error = null;
        _message = null;
        try
        {
            _status = await Runtime.CrafterStatusAsync();
            if (!_status.Available)
            {
                _error = _status.Error;
                return;
            }
            var result = await Runtime.CrafterCatalogAsync(refresh);
            _catalog = result.Catalog;
            _error = result.Error;
            if (_catalog is not null)
            {
                _basesById = [];
                foreach (var b in _catalog.Bases) _basesById.TryAdd(b.Id, b);
                _uniqueClasses = [.. _catalog.Uniques.Select(u => u.Class).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                _itemClasses = [.. _catalog.Bases.Select(b => b.Class).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                _rowsKey = "";
                _rows = [];
                try
                {
                    _display = CrafterLanguage.Load(_catalog, L.Current.Language, SettingsStore.DataDirectory, out string? translationError);
                    _translationError = translationError;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
                    or System.Text.Json.JsonException or ArgumentException or FormatException or KeyNotFoundException)
                {
                    _display = null;
                    _translationError = e.Message;
                }
                _hasCustomTranslations = Runtime.HasCustomCrafterTranslations(L.Current.Language);
                await LoadSavedAsync();
                if (_gem is not null) DropStaleImbue(_gemItem);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or TimeoutException or System.Text.Json.JsonException)
        {
            _error = e.Message;
        }
        finally
        {
            _loading = false;
        }
    }

    static string ImportClass(ImportLine line) => line.Status switch
    {
        ImportStatus.Mod => "mod",
        ImportStatus.Used => "used",
        ImportStatus.Unmatched => "unmatched",
        _ => "skipped",
    };

    async Task RefreshStatusAsync()
    {
        try { _status = await Runtime.CrafterStatusAsync(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { }
    }

    async Task LoadSavedAsync()
    {
        try
        {
            var unique = await Runtime.CraftedItemsAsync(WebCraftedStore.Unique);
            var item = await Runtime.CraftedItemsAsync(WebCraftedStore.Item);
            var gem = await Runtime.CraftedItemsAsync(WebCraftedStore.Gem);
            _savedUniques = unique.Items;
            _savedItems = item.Items;
            _savedGems = gem.Items;
            if (_savedSelected is not null)
            {
                var saved = (_tab switch
                {
                    "unique" => _savedUniques,
                    "gem" => _savedGems,
                    _ => _savedItems,
                }).FirstOrDefault(i => i.Key == _savedSelected.Key);
                _savedSelected = saved;
            }
            string? error = unique.Error ?? item.Error ?? gem.Error;
            if (error is not null) Fail(error);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
    }

    void SetTab(string tab)
    {
        _tab = tab;
        _pendingGive = null;
        _pendingReset = false;
    }

    // ---------------------------------------------------------------------
    // Shared labels and helpers

    string ClassName(string itemClass) => _display?.ClassName(itemClass) ?? _catalog?.Classes.GetValueOrDefault(itemClass) ?? itemClass;
    string BaseName(CraftBase? b) => b is null ? "" : _display?.BaseName(b) ?? b.Name;
    string BaseNameOf(string id) => _basesById.GetValueOrDefault(id) is { } b ? BaseName(b) : id;
    string WordText(RareWord word) => _display?.WordText(word) ?? word.Text;
    string StatLabel(CraftStat stat) => _display?.StatLabel(stat) ?? stat.Id.Replace('_', ' ');

    IReadOnlyList<string> ModDisplayLines(CraftMod mod, IReadOnlyList<int>? values = null) =>
        _display is not null ? _display.Lines(mod, values) : _catalog?.Lines(mod, values) ?? [];

    static string StateName(string state) => state switch
    {
        "corrupted" => L.Text("Corrupted"),
        "mirrored" => L.Text("Mirrored"),
        "split" => L.Text("Split"),
        "synthesised" => L.Text("Synthesised"),
        "shaper" => L.Text("Shaper"),
        "elder" => L.Text("Elder"),
        "crusader" => L.Text("Crusader"),
        "redeemer" => L.Text("Redeemer"),
        "hunter" => L.Text("Hunter"),
        "warlord" => L.Text("Warlord"),
        _ => state,
    };

    string BaseDetail(CraftBase b)
    {
        var parts = new List<string> { ClassName(b.Class), L.Text("level {0}", b.DropLevel) };
        string[] names = [L.Text("Str"), L.Text("Dex"), L.Text("Int")];
        var attributes = b.Requirements.Select((r, i) => r > 0 ? $"{names[i]} {r}" : null).OfType<string>().ToList();
        if (attributes.Count > 0) parts.Add(string.Join(" ", attributes));
        return string.Join(" · ", parts);
    }

    string ModLines(CraftBase? b, CraftedMod m, CraftMod mod)
    {
        var lines = _display is not null ? _display.Lines(b, m, mod) : _catalog?.Lines(b, m, mod) ?? [];
        return lines.Count > 0 ? string.Join("\n", lines) : $"{ModName(mod)}: {string.Join(", ", m.Values)}";
    }

    string ModName(CraftMod mod) => _display?.ModName(mod) is { Length: > 0 } name ? name : mod.Name;

    string ModShortName(CraftMod? mod)
    {
        if (mod is null) return "";
        string name = ModName(mod);
        int i = name.IndexOf('(');
        return i > 0 ? name[..i].Trim() : name;
    }

    string ThemeOptionLabel(CraftTheme theme)
    {
        if (_display is not null)
        {
            var displayLines = _display.ThemeLines(theme);
            string displayName = _display.ThemeName(theme);
            if (!string.IsNullOrWhiteSpace(displayName)) return displayLines.Count > 0 ? $"{displayName} — {string.Join(" ", displayLines)}" : displayName;
            if (displayLines.Count > 0) return string.Join(" ", displayLines);
        }
        if (!string.IsNullOrWhiteSpace(theme.Name)) return theme.Name;
        var lines = _catalog?.ThemeLines(theme) ?? [];
        return lines.Count > 0 ? string.Join(" ", lines) : theme.Value.ToString(CultureInfo.InvariantCulture);
    }

    static string RarityName(string rarity) => rarity switch
    {
        "normal" => L.Text("Normal"),
        "magic" => L.Text("Magic"),
        "rare" => L.Text("Rare"),
        "unique" => L.Text("Unique"),
        _ => rarity,
    };

    string OptionLabel(CrafterCatalog catalog, CraftBase? b, string id, IReadOnlyList<int>? values)
    {
        if (catalog.Mods.GetValueOrDefault(id) is not { } mod) return id;
        var specimen = new CraftedMod { Id = id, Section = "explicit", Values = values is null ? [] : [.. values] };
        var lines = _display is not null ? _display.Lines(b, specimen, mod) : catalog.Lines(b, specimen, mod);
        return lines.Count > 0 ? string.Join(" ", lines) : id;
    }

    // ---------------------------------------------------------------------
    // Unique crafter

    IReadOnlyList<CraftUnique> FilteredUniques
    {
        get
        {
            if (_catalog is null) return [];
            string[] tokens = _uniqueSearch.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return [.. _catalog.Uniques
                .Where(u => (_uniqueClass.Length == 0 || u.Class == _uniqueClass)
                    && tokens.All(t => u.Name.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || BaseNameOf(u.Base).Contains(t, StringComparison.OrdinalIgnoreCase)
                        || ClassName(u.Class).Contains(t, StringComparison.OrdinalIgnoreCase)
                        || u.Class.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || u.Base.Contains(t, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    void OpenUnique(CraftUnique unique)
    {
        if (_catalog is null) return;
        _unique = unique;
        _mode = "none";
        _corruptionId = null;
        _corruptionSearch = "";
        _uniqueMethodSearch = "";
        _uniqueMethodIndex = 0;
        _pendingGive = null;
        _pendingDelete = null;
        _pendingReset = false;
        _savedSelected = null;
        _uniqueItem = new CraftedItem
        {
            Unique = unique.Name,
            UniqueMode = _mode,
            Base = unique.Base,
            Rarity = "unique",
            ItemLevel = unique.ItemLevel,
            Quality = 0,
            States = [.. unique.States],
            Mods = UniqueCrafting.RollModifiers(unique, _catalog.Mods, Random.Shared),
        };
    }

    void NewUniqueItem()
    {
        if (_unique is not null) OpenUnique(_unique);
    }

    CraftBase? UniqueBase => _unique is null ? null : _basesById.GetValueOrDefault(_unique.Base);

    int UniqueMaxQuality => Math.Max(30, _unique?.MaxQuality ?? 0);

    void SetUniqueLevel(ChangeEventArgs e)
    {
        if (ParseInt(e.Value) is int value) _uniqueItem.ItemLevel = Math.Clamp(value, 1, 100);
    }

    void SetUniqueQuality(ChangeEventArgs e)
    {
        if (ParseInt(e.Value) is int value) _uniqueItem.Quality = Math.Clamp(value, 0, UniqueMaxQuality);
    }

    void SetUniqueQualityType(ChangeEventArgs e)
    {
        string? id = e.Value?.ToString();
        _uniqueItem.QualityType = string.IsNullOrEmpty(id) ? null : id;
        if (_uniqueItem.QualityType is not null && _uniqueItem.Quality == 0) _uniqueItem.Quality = 20;
        else if (_uniqueItem.QualityType is null && UniqueBase is { Quality: false }) _uniqueItem.Quality = 0;
    }

    void OnUniqueFoulbornChanged(ChangeEventArgs e)
    {
        bool on = e.Value is true;
        if (on) _uniqueItem.Foulborn = true;
        else
        {
            RestoreFoulbornOriginals();
            _uniqueItem.Foulborn = false;
        }
        _pendingGive = null;
    }

    bool IsFoulborn(CraftedMod m, int slot) =>
        _unique is not null && _uniqueItem.Foulborn && slot < _unique.Mods.Count
        && _unique.Mods[slot].Section == m.Section && _unique.Mods[slot].Foulborn?.Any(o => o.Id == m.Id) == true;

    void RestoreFoulbornOriginals()
    {
        if (_unique is null) return;
        for (int i = 0; i < _unique.Mods.Count && i < _uniqueItem.Mods.Count; i++)
        {
            var original = _unique.Mods[i];
            if (original.Section == "explicit" && original.Foulborn?.Any(o => o.Id == _uniqueItem.Mods[i].Id) == true)
                _uniqueItem.Mods[i] = new CraftedMod { Id = original.Id, Section = original.Section, Values = [.. original.Values] };
        }
    }

    string UniqueKindOf(CraftMod mod, CraftedMod m, int slot) => IsFoulborn(m, slot) ? L.Text("Foulborn")
        : m.Section == "enchant" ? L.Text("Enchantment")
        : mod.Generation == 5 ? L.Text("Corruption")
        : m.Section == "implicit" ? L.Text("Implicit") : L.Text("Modifier");

    void SetMode(string mode)
    {
        if (_unique is null || _catalog is null) return;
        _pendingGive = null;
        if (mode == "volatile" && !_unique.Volatile)
        {
            Fail(L.Text("A Volatile Vaal Orb cannot be used on this unique."));
            return;
        }
        string previous = _mode;
        if (mode != "vaal") RemoveChosenCorruption();
        if (mode == "volatile")
        {
            EnsureCorrupted();
            _uniqueItem.Mods = UniqueCrafting.RollVolatile(_unique, _catalog.Mods, Random.Shared, _uniqueItem.Mods);
            _mode = "volatile";
        }
        else
        {
            if (previous == "volatile") ClampExplicitToNative();
            if (mode == "vaal")
            {
                EnsureCorrupted();
                _mode = "vaal";
            }
            else
            {
                _mode = "none";
                if (!IsInherent("corrupted")) _uniqueItem.States.Remove("corrupted");
            }
        }
        _uniqueItem.UniqueMode = _mode;
    }

    bool IsInherent(string state) => _unique?.States.Contains(state) == true;

    void EnsureCorrupted()
    {
        if (!_uniqueItem.States.Contains("corrupted")) _uniqueItem.States.Add("corrupted");
    }

    void ClampExplicitToNative()
    {
        if (_catalog is null || _unique is null) return;
        for (int index = 0; index < _uniqueItem.Mods.Count; index++)
        {
            var m = _uniqueItem.Mods[index];
            if (m.Section != "explicit" || !_catalog.Mods.TryGetValue(m.Id, out var mod)) continue;
            var uniqueMod = UniqueCrafting.ActiveMod(_unique, m, index);
            for (int i = 0; i < mod.Stats.Count && i < m.Values.Count; i++)
            {
                var (min, max) = NativeRange(uniqueMod, mod, i);
                m.Values[i] = Math.Clamp(m.Values[i], min, max);
            }
        }
    }

    static (int Min, int Max) NativeRange(UniqueMod? uniqueMod, CraftMod mod, int index)
    {
        if (uniqueMod is not null && index < uniqueMod.Ranges.Count)
        {
            var (a, b) = uniqueMod.Ranges[index];
            return (Math.Min(a, b), Math.Max(a, b));
        }
        var stat = mod.Stats[index];
        return (Math.Min(stat.Min, stat.Max), Math.Max(stat.Min, stat.Max));
    }

    (int Min, int Max) UniqueValueRange(int slot, CraftMod mod, int statIndex)
    {
        var m = _uniqueItem.Mods[slot];
        var uniqueMod = _unique is null ? null : UniqueCrafting.ActiveMod(_unique, m, slot);
        var native = NativeRange(uniqueMod, mod, statIndex);
        return _mode == "volatile" && m.Section == "explicit"
            ? UniqueCrafting.VolatileRange(mod, mod.Stats[statIndex], native)
            : native;
    }

    void RerollModifiers()
    {
        if (_unique is null || _catalog is null || !UniqueCrafting.HasRolls(_unique)) return;
        _pendingGive = null;
        _uniqueItem.Mods = UniqueCrafting.RollModifiers(_unique, _catalog.Mods, Random.Shared, _uniqueItem.Mods);
        if (_mode == "volatile")
        {
            EnsureCorrupted();
            _uniqueItem.Mods = UniqueCrafting.RollVolatile(_unique, _catalog.Mods, Random.Shared, _uniqueItem.Mods);
        }
    }

    IReadOnlyList<UniqueRollOption> RollChoices(int slot) =>
        _unique is not null && _catalog is not null
            ? [.. UniqueCrafting.OptionsForSlot(_unique, _uniqueItem.Mods, slot, _catalog.Mods)]
            : [];

    static bool SameRollOption(UniqueRollOption a, UniqueRollOption? b) =>
        b is not null && a.Id == b.Id && a.Values.SequenceEqual(b.Values);

    int CurrentRollIndex(int slot, IReadOnlyList<UniqueRollOption> choices)
    {
        if (_unique is null) return -1;
        var current = UniqueCrafting.OptionForSlot(_unique, _uniqueItem.Mods, slot);
        for (int i = 0; i < choices.Count; i++) if (SameRollOption(choices[i], current)) return i;
        return -1;
    }

    void ChooseRollOption(int slot, ChangeEventArgs e)
    {
        if (_unique is null || _catalog is null || ParseInt(e.Value) is not int choiceIndex) return;
        if (slot < 0 || slot >= _uniqueItem.Mods.Count) return;
        var choices = RollChoices(slot);
        if (choiceIndex < 0 || choiceIndex >= choices.Count) return;
        var option = choices[choiceIndex];
        var replacement = new CraftedMod { Id = option.Id, Section = _uniqueItem.Mods[slot].Section, Values = [.. option.Values] };
        if (_mode == "volatile")
            replacement = UniqueCrafting.RollVolatileMod(_unique, _catalog.Mods, Random.Shared, replacement, slot);
        _uniqueItem.Mods[slot] = replacement;
        _pendingGive = null;
    }

    string RollOptionLabel(UniqueRollOption option)
    {
        if (!string.IsNullOrWhiteSpace(option.Label)) return option.Label!;
        if (_catalog is not null && _catalog.Mods.TryGetValue(option.Id, out var mod))
        {
            var lines = _display is not null
                ? _display.Lines(UniqueBase, new CraftedMod { Id = option.Id, Section = "explicit", Values = [.. option.Values] }, mod)
                : _catalog.Lines(UniqueBase, new CraftedMod { Id = option.Id, Section = "explicit", Values = [.. option.Values] }, mod);
            if (lines.Count > 0) return string.Join(" ", lines);
        }
        return option.Id;
    }

    int FoulbornSelectedIndex(UniqueMod original, CraftedMod m)
    {
        if (original.Foulborn is null) return 0;
        for (int i = 0; i < original.Foulborn.Count; i++)
            if (original.Foulborn[i].Id == m.Id) return i + 1;
        return 0;
    }

    void SetFoulbornReplacement(int slot, ChangeEventArgs e)
    {
        if (_unique is null || _catalog is null || ParseInt(e.Value) is not int chosen) return;
        if (slot < 0 || slot >= _unique.Mods.Count || slot >= _uniqueItem.Mods.Count) return;
        var original = _unique.Mods[slot];
        if (original is not { Section: "explicit", Foulborn: { Count: > 0 } options }) return;
        if (chosen == 0)
        {
            if (_uniqueItem.Mods[slot].Id == original.Id) return;
            _uniqueItem.Mods[slot] = new CraftedMod { Id = original.Id, Section = original.Section, Values = [.. original.Values] };
        }
        else
        {
            if (chosen - 1 >= options.Count) return;
            var option = options[chosen - 1];
            if (_uniqueItem.Mods[slot].Id == option.Id) return;
            if (UniqueCrafting.FoulbornCount(_unique, _uniqueItem.Mods) >= UniqueCrafting.MaxFoulborn) return;
            _uniqueItem.Mods[slot] = new CraftedMod { Id = option.Id, Section = original.Section, Values = [.. option.Values] };
        }
        _pendingGive = null;
    }

    void SetUniqueValue(int slot, int statIndex, ChangeEventArgs e)
    {
        if (_catalog is null || slot < 0 || slot >= _uniqueItem.Mods.Count || ParseInt(e.Value) is not int value) return;
        var m = _uniqueItem.Mods[slot];
        if (!_catalog.Mods.TryGetValue(m.Id, out var mod) || statIndex < 0 || statIndex >= mod.Stats.Count) return;
        while (m.Values.Count < mod.Stats.Count)
        {
            var stat = mod.Stats[m.Values.Count];
            m.Values.Add(Math.Max(stat.Min, stat.Max));
        }
        m.Values[statIndex] = value;
        _pendingGive = null;
    }

    IReadOnlyList<(CraftMod Mod, string Text)> CorruptionMods()
    {
        if (_catalog is null || _unique is null || UniqueBase is not { } b) return [];
        var tokens = _corruptionSearch.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var rows = new List<(CraftMod, string)>();
        foreach (var mod in _catalog.Pool(b, "corrupted"))
        {
            var lines = ModDisplayLines(mod);
            string text = lines.Count > 0 ? string.Join("\n", lines) : $"{mod.Id} ({string.Join(", ", mod.Stats.Select(s => s.Id))})";
            if (tokens.Length > 0 && !tokens.All(t => text.Contains(t, StringComparison.OrdinalIgnoreCase)
                || mod.Id.Contains(t, StringComparison.OrdinalIgnoreCase)
                || mod.Tags.Any(tag => tag.Contains(t, StringComparison.OrdinalIgnoreCase)))) continue;
            rows.Add((mod, text));
            if (rows.Count >= 120) break;
        }
        return rows;
    }

    void AddCorruption(CraftMod mod)
    {
        if (_unique is null) return;
        if (_mode != "vaal") SetMode("vaal");
        if (_mode != "vaal") return;
        RemoveChosenCorruption();
        _uniqueItem.Mods.Add(new CraftedMod
        {
            Id = mod.Id,
            Section = "implicit",
            Values = [.. mod.Stats.Select(s => Math.Max(s.Min, s.Max))],
        });
        _corruptionId = mod.Id;
        _pendingGive = null;
    }

    void RemoveChosenCorruption()
    {
        if (_unique is not null)
        {
            int trailingStart = UniqueCrafting.TrailingModStartIndex(_unique, _uniqueItem.Mods, _uniqueItem.ItemLevel, _catalog?.Mods);
            if (_uniqueItem.Mods.Count > trailingStart
                && _uniqueItem.Mods.FindIndex(trailingStart, m => m.Section == "implicit") is var at and >= 0)
                _uniqueItem.Mods.RemoveAt(at);
        }
        _corruptionId = null;
        _pendingGive = null;
    }

    void SetUniqueMethod(ChangeEventArgs e)
    {
        if (ParseInt(e.Value) is int value) _uniqueMethodIndex = Math.Max(0, value);
    }

    IReadOnlyList<EnchantOutcome> UniqueMethodOutcomes(IReadOnlyList<CraftEnchanting> methods, int index)
    {
        if (_catalog is null || methods.Count == 0) return [];
        int clamped = Math.Clamp(index, 0, methods.Count - 1);
        var display = _display ?? new CrafterLanguage(_catalog);
        return display.EnchantOutcomes(methods[clamped], _uniqueMethodSearch.Trim());
    }

    void AddUniqueEnchantment(EnchantOutcome outcome, CraftEnchanting method)
    {
        if (_unique is null || _catalog is null) return;
        int trailingStart = UniqueCrafting.TrailingModStartIndex(_unique, _uniqueItem.Mods, _uniqueItem.ItemLevel, _catalog.Mods);
        _catalog.AddEnchantment(_uniqueItem.Mods, method, outcome.Passive is { } passive
            ? new CraftedMod { Id = outcome.Mod.Id, Section = "enchant", Values = [passive.Value] }
            : CrafterCatalog.NewMod(UniqueBase, outcome.Mod, "enchant"), trailingStart);
        _pendingGive = null;
        _messageOk = true;
        _message = L.Text("Added enchantment {0}", outcome.Text.Replace('\n', ' '));
    }

    void RemoveUniqueEnchantment(int index)
    {
        if (_unique is null || _catalog is null || index < 0 || index >= _uniqueItem.Mods.Count) return;
        if (_uniqueItem.Mods[index].Section != "enchant") return;
        _uniqueItem.Mods.RemoveAt(index);
        int trailingStart = UniqueCrafting.TrailingModStartIndex(_unique, _uniqueItem.Mods, _uniqueItem.ItemLevel, _catalog.Mods);
        _catalog.RenumberEnchantments(_uniqueItem.Mods, _catalog.Enchantings(UniqueBase, _unique), trailingStart);
        _pendingGive = null;
    }

    IReadOnlyList<string> PassiveLines(CraftPassive? passive) =>
        passive is null ? [] : _display is not null ? _display.PassiveLines(passive) : _catalog?.PassiveLines(passive) ?? [];

    string UniqueTitle => _unique is null ? "" : _uniqueItem.Foulborn ? L.Text("Foulborn {0}", _unique.Name) : _unique.Name;

    string UniqueSummary() => _unique is null ? "" : $"{_unique.Name}{(_uniqueItem.Foulborn ? " (Foulborn)" : "")} ({_uniqueItem.ItemLevel}, {ClassName(_unique.Class)})";

    // ---------------------------------------------------------------------
    // Item crafter

    IReadOnlyList<CraftBase> FilteredBases
    {
        get
        {
            if (_catalog is null) return [];
            string[] tokens = _itemSearch.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return [.. _catalog.Bases
                .Where(b => (_itemClass.Length == 0 || b.Class == _itemClass)
                    && tokens.All(t => b.Name.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || BaseName(b).Contains(t, StringComparison.OrdinalIgnoreCase)
                        || b.Id.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || b.Class.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || ClassName(b.Class).Contains(t, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(b => b.Class, StringComparer.Ordinal)
                .ThenBy(b => b.DropLevel)
                .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    void SetBase(CraftBase b)
    {
        if (_catalog is null) return;
        _pendingGive = null;
        _base = b;
        _item.Base = b.Id;
        _item.Mods = _catalog.ModsOnBase(b, _item.Mods);
        if (!_catalog.QualitiesOf(b).Any(q => q.Id == _item.QualityType)) _item.QualityType = null;
        if (!b.Quality && _item.QualityType is null) _item.Quality = 0;
        if (b.Sockets == 0) _item.Sockets = null;
        _rowsKey = "";
        _modKindIndex = Math.Clamp(_modKindIndex, 0, Math.Max(0, ModKinds().Count - 1));
    }

    void SetRarity(string rarity)
    {
        _item.Rarity = rarity;
        if (rarity != "rare")
        {
            _nameFirst = null;
            _nameSecond = null;
            _item.Name = null;
        }
    }

    void SetItemLevel(ChangeEventArgs e)
    {
        if (ParseInt(e.Value) is int value) _item.ItemLevel = Math.Clamp(value, 1, 100);
    }

    int ItemMaxQuality => 30;

    void SetItemQuality(ChangeEventArgs e)
    {
        if (ParseInt(e.Value) is int value) _item.Quality = Math.Clamp(value, 0, ItemMaxQuality);
    }

    void SetItemQualityType(ChangeEventArgs e)
    {
        string? id = e.Value?.ToString();
        _item.QualityType = string.IsNullOrEmpty(id) ? null : id;
        if (_item.QualityType is not null && _item.Quality == 0) _item.Quality = 20;
        else if (_item.QualityType is null && _base is { Quality: false }) _item.Quality = 0;
    }

    void SetItemSockets(ChangeEventArgs e)
    {
        string text = (e.Value?.ToString() ?? "").Trim();
        _item.Sockets = text.Length == 0 ? null : text;
        _pendingGive = null;
    }

    void SetState(string state, bool on)
    {
        if (on) { if (!_item.States.Contains(state)) _item.States.Add(state); }
        else _item.States.Remove(state);
        _pendingGive = null;
    }

    void ClearMods()
    {
        _item.Mods.Clear();
        _pendingGive = null;
    }

    string? SocketErrorText => ParseSockets(_item.Sockets, out string? error) is null ? error : null;

    (List<char> Colours, List<int> Groups)? ParseSockets(string? layout, out string? error)
    {
        error = null;
        var colours = new List<char>();
        var groups = new List<int>();
        foreach (string word in (layout ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int size = 0;
            foreach (char c in word)
            {
                if (c == '-') continue;
                if (c is not ('R' or 'G' or 'B' or 'W'))
                {
                    error = L.Text("'{0}' is not a socket colour (R, G, B or W)", c);
                    return null;
                }
                colours.Add(c);
                size++;
            }
            if (size > 0) groups.Add(size);
        }
        if (_base is not null && colours.Count > _base.Sockets)
        {
            error = L.Text("{0} has room for at most {1} sockets", BaseName(_base), _base.Sockets);
            return null;
        }
        return (colours, groups);
    }

    List<(char Colour, bool Link)> SocketCells(string? layout)
    {
        var cells = new List<(char, bool)>();
        if (ParseSockets(layout, out _) is not var (colours, groups)) return cells;
        int at = 0;
        foreach (int group in groups)
        {
            for (int i = 0; i < group; i++, at++)
            {
                if (i > 0) cells.Add(('\0', true));
                cells.Add((colours[at], false));
            }
            if (at < colours.Count) cells.Add((' ', true));
        }
        return cells;
    }

    List<ModKindChoice> ModKinds()
    {
        if (_catalog is null) return [];
        var kinds = new List<ModKindChoice>
        {
            new(L.Text("Prefixes"), "pool", "explicit", m => m.Prefix),
            new(L.Text("Suffixes"), "pool", "explicit", m => m.Suffix),
            new(L.Text("Crafted (bench)"), "crafted", "explicit", _ => true),
        };
        foreach (string influence in Influences)
            if (_base?.Pools.ContainsKey(influence) == true)
                kinds.Add(new(L.Text("{0} modifiers", StateName(influence)), influence, "explicit", _ => true));
        if (_base?.Enchants.Count > 0) kinds.Add(new(L.Text("Enchantments"), "enchants", "enchant", _ => true));
        foreach (var method in _catalog.Enchantings(_base))
            kinds.Add(new(method.DisplayName, "enchanting", "enchant", _ => true, "", method, "method:" + method.Pool + ":" + method.Name));
        kinds.Add(new(L.Text("Corruption implicits"), "corrupted", "implicit", _ => true));
        kinds.Add(new(L.Text("Eldritch implicits"), "eldritch", "implicit", _ => true));
        foreach (var source in _catalog.Sources)
            kinds.Add(new(source.Name, "", "", _ => true, source.Id));
        kinds.Add(new(L.Text("Any modifier (no rules)"), "", "", _ => true));
        return kinds;
    }

    IReadOnlyList<ModChoiceRow> PickerRows(IReadOnlyList<ModKindChoice> kinds, int kindIndex)
    {
        if (_catalog is null || _base is null || kinds.Count == 0) return [];
        int selectedIndex = Math.Clamp(kindIndex, 0, kinds.Count - 1);
        string key = $"{_base.Id}|{selectedIndex}|{_modSearch}|{_bestTiers}|{_anyLevel}|{_item.ItemLevel}|"
            + string.Join(";", _item.Mods.Select(m => m.Id + ":" + string.Join(",", m.Values)));
        if (key == _rowsKey) return _rows;
        var kind = kinds[selectedIndex];
        string[] tokens = _modSearch.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int level = _item.ItemLevel;

        if (kind.Method is { } method)
        {
            var display = _display ?? new CrafterLanguage(_catalog);
            var enchantRows = display.EnchantOutcomes(method, _modSearch.Trim())
                .Select(o => new ModChoiceRow(o.Mod, o.Text, o.Detail, "", "enchant", method.Pool, "",
                    method, o.Passive, o.Opacity))
                .ToList();
            _rowsKey = key;
            _rows = enchantRows;
            return enchantRows;
        }

        IEnumerable<(CraftMod Mod, int Pool)> mods;
        if (kind.Source.Length > 0)
            mods = _catalog.Mods.Values.Where(m => m.Sources?.Contains(kind.Source) == true).Select(m => (m, -1));
        else if (kind.Pool.Length == 0)
            mods = _catalog.Mods.Values.Select(m => (m, -1));
        else if (kind.Pool == "enchants")
            mods = _base.Enchants.Select(e => _catalog.Mods.GetValueOrDefault(e.Id)).OfType<CraftMod>().Select(m => (m, -1));
        else
        {
            int poolId = _catalog.PoolId(_base, kind.Pool, _item.Mods);
            mods = _catalog.Pools.TryGetValue(poolId, out var listed)
                ? listed.Where(kind.Filter).Select(m => (m, poolId))
                : [];
        }
        mods = mods.Where(p => !p.Mod.Legacy || kind.Source.Length > 0);

        var rows = new List<ModChoiceRow>();
        foreach (var group in mods.GroupBy(p => p.Mod.Group))
        {
            var tiers = group.OrderByDescending(p => p.Mod.Level).ToList();
            var shown = _bestTiers ? tiers.Where(p => _anyLevel || p.Mod.Level <= level).Take(1) : tiers.Where(p => _anyLevel || p.Mod.Level <= level);
            foreach (var (mod, poolId) in shown)
            {
                string text = "";
                bool matches = tokens.Length == 0;
                if (!matches)
                {
                    matches = tokens.All(t => mod.Id.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || mod.Name.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || mod.Stats.Any(s => s.Id.Contains(t, StringComparison.OrdinalIgnoreCase))
                        || mod.Tags.Any(tag => tag.Contains(t, StringComparison.OrdinalIgnoreCase)));
                }
                if (!matches)
                {
                    if (kind.Pool == "enchants")
                    {
                        var lines = ModDisplayLines(mod, CrafterCatalog.NewMod(_base, mod, kind.Section).Values);
                        text = lines.Count > 0 ? string.Join("\n", lines) : "";
                    }
                    if (text.Length == 0 && kind.Pool != "enchants")
                    {
                        var lines = ModDisplayLines(mod);
                        text = lines.Count > 0 ? string.Join("\n", lines) : "";
                    }
                    matches = tokens.All(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
                }
                if (!matches) continue;
                if (text.Length == 0)
                {
                    var values = kind.Pool == "enchants" ? CrafterCatalog.NewMod(_base, mod, kind.Section).Values : null;
                    var lines = ModDisplayLines(mod, values);
                    text = lines.Count > 0 ? string.Join("\n", lines) : $"{mod.Id} ({string.Join(", ", mod.Stats.Select(s => s.Id))})";
                }
                int tier = poolId >= 0 ? _catalog.Tier(poolId, mod) : 0;
                string tierText = tier > 0 ? $"T{tier}" : "—";
                string section = kind.Section.Length > 0 ? kind.Section : mod.DefaultSection;
                rows.Add(new ModChoiceRow(mod, text, $"{mod.Id} · {L.Text("item level {0}", mod.Level)}", tierText, section, poolId,
                    $"{mod.Id} {mod.Name} {text} {string.Join(' ', mod.Tags)}"));
                if (rows.Count >= 250) break;
            }
            if (rows.Count >= 250) break;
        }
        _rowsKey = key;
        _rows = rows;
        return rows;
    }

    void SetModKind(ChangeEventArgs e)
    {
        if (ParseInt(e.Value) is int value) _modKindIndex = Math.Max(0, value);
    }

    void AddItemMod(ModChoiceRow row)
    {
        if (_catalog is null || _base is null) return;
        if (_item.Mods.Count >= 64)
        {
            Fail(L.Text("The item already has the maximum number of modifiers."));
            return;
        }
        if (row.Method is { } method)
        {
            _catalog.AddEnchantment(_item.Mods, method, row.Passive is { } passive
                ? new CraftedMod { Id = row.Mod.Id, Section = "enchant", Values = [passive.Value] }
                : CrafterCatalog.NewMod(_base, row.Mod, row.Section));
            _messageOk = true;
            _message = L.Text("Added {0}", row.Text.Replace('\n', ' '));
        }
        else
        {
            _item.Mods.Add(CrafterCatalog.NewMod(_base, row.Mod, row.Section));
        }
        _pendingGive = null;
    }

    int PoolOf(CraftMod mod, string section)
    {
        if (_base is null || _catalog is null) return -1;
        foreach (string key in _base.Pools.Keys)
        {
            if ((section == "implicit") != (key is "corrupted" or "eldritch")) continue;
            int id = _catalog.PoolId(_base, key, _item.Mods);
            if (_catalog.Pools.TryGetValue(id, out var pool) && pool.Any(p => p.Id == mod.Id)) return id;
        }
        return -1;
    }

    int AffixLimit => _item.Rarity switch
    {
        "magic" => 1,
        "rare" => _base?.Class is "Jewel" or "AbyssJewel" ? 2 : 3,
        _ => 0,
    };

    (int Prefixes, int Suffixes) AffixCounts()
    {
        int prefixes = 0, suffixes = 0;
        if (_catalog is not null)
            foreach (var m in _item.Mods)
                if (m.Section == "explicit" && _catalog.Mods.GetValueOrDefault(m.Id) is { } mod)
                {
                    if (mod.Prefix) prefixes++;
                    if (mod.Suffix) suffixes++;
                }
        return (prefixes, suffixes);
    }

    bool HasFamilyClash(CraftedMod m, CraftMod mod)
    {
        if (m.Section != "explicit" || _catalog is null) return false;
        int count = 0;
        foreach (var other in _item.Mods)
            if (other.Section == "explicit" && _catalog.Mods.GetValueOrDefault(other.Id) is { } otherMod
                && otherMod.Families.Any(mod.Families.Contains))
                count++;
        return count > 1;
    }

    string ItemKindOf(CraftMod mod, CraftedMod m) => m.Section == "enchant" ? L.Text("Enchantment") : mod.Generation switch
    {
        1 => mod.Domain == 9 ? L.Text("Crafted prefix") : L.Text("Prefix"),
        2 => mod.Domain == 9 ? L.Text("Crafted suffix") : L.Text("Suffix"),
        5 => L.Text("Corruption"),
        28 => L.Text("Exarch"),
        29 => L.Text("Eater"),
        _ => m.Section == "implicit" ? L.Text("Implicit") : L.Text("Modifier"),
    };

    void MoveMod(int index, int by)
    {
        int to = Math.Clamp(index + by, 0, _item.Mods.Count - 1);
        if (index < 0 || index >= _item.Mods.Count || index == to) return;
        var m = _item.Mods[index];
        _item.Mods.RemoveAt(index);
        _item.Mods.Insert(to, m);
        if (_catalog is not null) _catalog.RenumberEnchantments(_item.Mods, _catalog.Enchantings(_base));
        _pendingGive = null;
    }

    void RemoveMod(int index)
    {
        if (index < 0 || index >= _item.Mods.Count) return;
        _item.Mods.RemoveAt(index);
        if (_catalog is not null) _catalog.RenumberEnchantments(_item.Mods, _catalog.Enchantings(_base));
        _pendingGive = null;
    }

    void ChangeItemTier(int index, ChangeEventArgs e)
    {
        if (_catalog is null || _base is null || index < 0 || index >= _item.Mods.Count || ParseInt(e.Value) is not int choice) return;
        var m = _item.Mods[index];
        if (!_catalog.Mods.TryGetValue(m.Id, out var mod)) return;
        int pool = PoolOf(mod, m.Section);
        if (pool < 0) return;
        var tiers = _catalog.Tiers(pool, mod);
        if (choice < 0 || choice >= tiers.Count) return;
        _item.Mods[index] = CrafterCatalog.NewMod(_base, tiers[choice], m.Section);
        _pendingGive = null;
    }

    void ChangeClusterSocket(int index, ChangeEventArgs e)
    {
        if (_catalog is null || _base?.Cluster is not { Sockets.Count: > 1 } sized || ParseInt(e.Value) is not int choice) return;
        if (index < 0 || index >= _item.Mods.Count || choice < 0 || choice >= sized.Sockets.Count) return;
        if (_catalog.Mods.GetValueOrDefault(sized.Sockets[choice].Mod) is not { } chosen) return;
        var m = _item.Mods[index];
        _item.Mods[index] = new CraftedMod { Id = chosen.Id, Section = m.Section, Values = [.. chosen.Stats.Select(s => Math.Max(s.Min, s.Max))] };
        _pendingGive = null;
    }

    void SetThemeValue(int index, int statIndex, ChangeEventArgs e)
    {
        if (index < 0 || index >= _item.Mods.Count || ParseInt(e.Value) is not int value) return;
        var m = _item.Mods[index];
        while (m.Values.Count <= statIndex) m.Values.Add(0);
        m.Values[statIndex] = value;
        _pendingGive = null;
    }

    void SetItemValue(int index, int statIndex, ChangeEventArgs e)
    {
        if (_catalog is null || index < 0 || index >= _item.Mods.Count || ParseInt(e.Value) is not int value) return;
        var m = _item.Mods[index];
        if (!_catalog.Mods.TryGetValue(m.Id, out var mod) || statIndex < 0 || statIndex >= mod.Stats.Count) return;
        while (m.Values.Count < mod.Stats.Count)
        {
            var stat = mod.Stats[m.Values.Count];
            m.Values.Add(Math.Max(stat.Min, stat.Max));
        }
        m.Values[statIndex] = value;
        _pendingGive = null;
    }

    void SetNameFirst(ChangeEventArgs e)
    {
        _nameFirst = ParseUInt(e.Value);
        _item.Name = _nameFirst is uint a && _nameSecond is uint b ? [a, b] : null;
    }

    void SetNameSecond(ChangeEventArgs e)
    {
        _nameSecond = ParseUInt(e.Value);
        _item.Name = _nameFirst is uint a && _nameSecond is uint b ? [a, b] : null;
    }

    void RandomName()
    {
        if (_catalog is null) return;
        var first = _catalog.Words.Where(w => w.List == 1).ToList();
        var second = _catalog.Words.Where(w => w.List == 2).ToList();
        if (first.Count == 0 || second.Count == 0) return;
        _nameFirst = first[Random.Shared.Next(first.Count)].Key;
        _nameSecond = second[Random.Shared.Next(second.Count)].Key;
        _item.Name = [_nameFirst.Value, _nameSecond.Value];
    }

    string RareName()
    {
        if (_item.Name is [var a, var b])
            return (_catalog?.Words.FirstOrDefault(w => w.List == 1 && w.Key == a) is { } first ? WordText(first) : "")
                + (_catalog?.Words.FirstOrDefault(w => w.List == 2 && w.Key == b) is { } second ? WordText(second) : "");
        return L.Text("(random name)");
    }

    string ItemName()
    {
        if (_base is null || _catalog is null) return "";
        if (_item.Rarity == "magic")
        {
            var mods = _item.Mods.Where(m => m.Section == "explicit")
                .Select(m => _catalog.Mods.GetValueOrDefault(m.Id)).OfType<CraftMod>().ToList();
            string prefix = ModShortName(mods.FirstOrDefault(m => m.Prefix));
            string suffix = ModShortName(mods.FirstOrDefault(m => m.Suffix));
            return string.Join(" ", new[] { prefix, BaseName(_base), suffix }.Where(s => s.Length > 0));
        }
        return BaseName(_base);
    }

    string ItemSummary() => _base is null ? "" : $"{_base.Name} ({_item.Rarity}, ilvl {_item.ItemLevel}, {_item.Mods.Count} mods)";

    // ---------------------------------------------------------------------
    // Copying and giving

    static string GiveKey(string spec) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(spec)));

    async Task CopyCommandAsync(string tab)
    {
        _message = null;
        _pendingReset = false;
        if (_catalog is null) return;
        string spec;
        if (tab == "unique")
        {
            if (_unique is null) return;
            if (_uniqueItem.Foulborn && UniqueCrafting.FoulbornCount(_unique, _uniqueItem.Mods) == 0)
            {
                Fail(L.Text("Choose at least one Foulborn replacement first."));
                return;
            }
            spec = _uniqueItem.Spec();
        }
        else if (tab == "gem")
        {
            if (_gem is null) return;
            DropStaleImbue(_gemItem);
            spec = _gemItem.Spec();
        }
        else
        {
            if (_base is null) return;
            spec = _item.Spec();
        }
        string command = "/item_give " + spec;
        bool copied = false;
        try { copied = await JS.InvokeAsync<bool>("waypointCopy", command); }
        catch (Exception e) when (e is JSException or InvalidOperationException or TaskCanceledException) { }
        _messageOk = copied;
        if (!copied)
        {
            Fail(L.Text("Could not copy the command. Select the command text and copy it manually."));
            return;
        }
        _message = command.Length > SwitchToSource.ChatBoxLimit
            ? L.Text("The command is on the clipboard, but it is {0} characters and the game's chat box takes {1}. Use Give item instead.", command.Length, SwitchToSource.ChatBoxLimit)
            : L.Text("The command is on the clipboard.");
        _messageOk = command.Length <= SwitchToSource.ChatBoxLimit;
    }

    async Task RequestGiveAsync(string tab)
    {
        _message = null;
        _pendingReset = false;
        if (_catalog is null) return;
        string spec;
        string summary;
        if (tab == "unique")
        {
            if (_unique is null) return;
            if (_mode == "vaal" && _corruptionId is null)
            {
                Fail(L.Text("Choose a corruption implicit from the Corruption implicits page, or switch to None or Volatile Vaal Orb."));
                return;
            }
            if (_uniqueItem.Foulborn && UniqueCrafting.FoulbornCount(_unique, _uniqueItem.Mods) == 0)
            {
                Fail(L.Text("Choose at least one Foulborn replacement first."));
                return;
            }
            spec = _uniqueItem.Spec();
            summary = UniqueSummary();
        }
        else if (tab == "gem")
        {
            if (_gem is null) return;
            DropStaleImbue(_gemItem);
            spec = _gemItem.Spec();
            summary = GemSummary();
        }
        else
        {
            if (_base is null) return;
            if (ParseSockets(_item.Sockets, out string? socketError) is null)
            {
                Fail(socketError ?? L.Text("The socket layout is invalid."));
                return;
            }
            spec = _item.Spec();
            summary = ItemSummary();
        }
        string user = await User() ?? "";
        string token = Confirmations.Create("item:give", GiveKey(spec), user);
        _pendingGive = new PendingGive(spec, summary, token);
    }

    void CancelGive()
    {
        _pendingGive = null;
        _message = null;
    }

    async Task ConfirmGiveAsync()
    {
        if (_pendingGive is not { } pending) return;
        _pendingGive = null;
        string user = await User() ?? "";
        if (!Confirmations.Consume(pending.Token, "item:give", GiveKey(pending.Spec), user))
        {
            Fail(L.Text("The confirmation expired or belongs to another session. Request it again."));
            return;
        }
        _giving = true;
        _message = null;
        try
        {
            var result = await Runtime.GiveCraftedItemAsync(pending.Spec, pending.Summary, user);
            _messageOk = result.Ok;
            _message = result.Ok ? L.Text("Given: {0}", result.Message) : result.Message;
            await RefreshStatusAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or TimeoutException or System.Text.Json.JsonException)
        {
            Fail(e.Message);
        }
        finally { _giving = false; }
    }

    // ---------------------------------------------------------------------
    // Small helpers

    static int? ParseInt(object? value)
    {
        if (value is int i) return i;
        return int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed : null;
    }

    static uint? ParseUInt(object? value)
    {
        if (value is uint u) return u;
        return uint.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.None, CultureInfo.InvariantCulture, out uint parsed)
            ? parsed : null;
    }

    async Task<string?> User() => (await Auth.GetAuthenticationStateAsync()).User.Identity?.Name;

    void Fail(string text)
    {
        _messageOk = false;
        _message = text;
    }
}
