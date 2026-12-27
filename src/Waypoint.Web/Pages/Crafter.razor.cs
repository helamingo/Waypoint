using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;
using Launcher.Core;

namespace Waypoint.Web.Pages;

public partial class Crafter
{
    static readonly string[] Influences = ["shaper", "elder", "crusader", "redeemer", "hunter", "warlord"];
    static readonly string[] ItemStates = ["corrupted", "mirrored", "split", "synthesised", .. Influences];

    sealed record ModKindChoice(string Label, string Pool, string Section, Func<CraftMod, bool> Filter, string Source = "");
    sealed record ModChoiceRow(CraftMod Mod, string Text, string Detail, string Tier, string Section, int PoolId, string SearchText);
    sealed record PendingGive(string Spec, string Summary, string Token);

    WebCrafterStatus? _status;
    CrafterCatalog? _catalog;
    Dictionary<string, CraftBase> _basesById = new(StringComparer.Ordinal);
    IReadOnlyList<string> _uniqueClasses = [];
    IReadOnlyList<string> _itemClasses = [];
    bool _started;
    bool _loading;
    bool _giving;
    string? _error;
    string? _message;
    bool _messageOk;
    string _tab = "unique";

    // Unique crafter state
    string _uniqueSearch = "";
    string _uniqueClass = "";
    string _corruptionSearch = "";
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

    PendingGive? _pendingGive;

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

    async Task RefreshStatusAsync()
    {
        try { _status = await Runtime.CrafterStatusAsync(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { }
    }

    void SetTab(string tab)
    {
        _tab = tab;
        _pendingGive = null;
    }

    // ---------------------------------------------------------------------
    // Shared labels and helpers

    string ClassName(string itemClass) => _catalog?.Classes.GetValueOrDefault(itemClass) ?? itemClass;
    string BaseName(CraftBase? b) => b?.Name ?? "";
    string BaseNameOf(string id) => _basesById.GetValueOrDefault(id)?.Name ?? id;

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
        var lines = _catalog?.Lines(b, m, mod) ?? [];
        return lines.Count > 0 ? string.Join("\n", lines) : $"{mod.Id}: {string.Join(", ", m.Values)}";
    }

    static string ModShortName(CraftMod? mod)
    {
        if (mod is null) return "";
        int i = mod.Name.IndexOf('(');
        return i > 0 ? mod.Name[..i].Trim() : mod.Name;
    }

    string ThemeOptionLabel(CraftTheme theme)
    {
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

    static string OptionLabel(CrafterCatalog catalog, CraftBase? b, string id, IReadOnlyList<int>? values)
    {
        if (catalog.Mods.GetValueOrDefault(id) is not { } mod) return id;
        var lines = catalog.Lines(b, new CraftedMod { Id = id, Section = "explicit", Values = values is null ? [] : [.. values] }, mod);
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
                        || u.Base.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || u.Class.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || BaseNameOf(u.Base).Contains(t, StringComparison.OrdinalIgnoreCase)))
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
        _pendingGive = null;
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
            var lines = _catalog.Lines(UniqueBase, new CraftedMod { Id = option.Id, Section = "explicit", Values = [.. option.Values] }, mod);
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
            var lines = _catalog.Lines(mod);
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
        if (_unique is not null && _uniqueItem.Mods.Count > _unique.Mods.Count
            && _uniqueItem.Mods[_unique.Mods.Count].Section == "implicit")
            _uniqueItem.Mods.RemoveAt(_unique.Mods.Count);
        _corruptionId = null;
        _pendingGive = null;
    }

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
        var start = _catalog.NewMods(b);
        var kept = _item.Mods.Where(m => m.Section == "explicit"
            && b.Pools.Keys.Any(k => _catalog.Pool(b, k, start).Any(p => p.Id == m.Id))).ToList();
        _base = b;
        _item.Base = b.Id;
        _item.Mods = [.. start, .. kept];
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
                        var lines = _catalog.Lines(mod, CrafterCatalog.NewMod(_base, mod, kind.Section).Values);
                        text = lines.Count > 0 ? string.Join("\n", lines) : "";
                    }
                    if (text.Length == 0 && kind.Pool != "enchants")
                    {
                        var lines = _catalog.Lines(mod);
                        text = lines.Count > 0 ? string.Join("\n", lines) : "";
                    }
                    matches = tokens.All(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
                }
                if (!matches) continue;
                if (text.Length == 0)
                {
                    var values = kind.Pool == "enchants" ? CrafterCatalog.NewMod(_base, mod, kind.Section).Values : null;
                    var lines = _catalog.Lines(mod, values);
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
        _item.Mods.Add(CrafterCatalog.NewMod(_base, row.Mod, row.Section));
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
        _pendingGive = null;
    }

    void RemoveMod(int index)
    {
        if (index < 0 || index >= _item.Mods.Count) return;
        _item.Mods.RemoveAt(index);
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
            return (_catalog?.Words.FirstOrDefault(w => w.List == 1 && w.Key == a)?.Text ?? "")
                + (_catalog?.Words.FirstOrDefault(w => w.List == 2 && w.Key == b)?.Text ?? "");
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
            return string.Join(" ", new[] { prefix, _base.Name, suffix }.Where(s => s.Length > 0));
        }
        return _base.Name;
    }

    string ItemSummary() => _base is null ? "" : $"{_base.Name} ({_item.Rarity}, ilvl {_item.ItemLevel}, {_item.Mods.Count} mods)";

    // ---------------------------------------------------------------------
    // Copying and giving

    static string GiveKey(string spec) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(spec)));

    async Task CopyCommandAsync(string tab)
    {
        _message = null;
        if (_catalog is null) return;
        if (tab == "unique")
        {
            if (_unique is null) return;
            if (_uniqueItem.Foulborn && UniqueCrafting.FoulbornCount(_unique, _uniqueItem.Mods) == 0)
            {
                Fail(L.Text("Choose at least one Foulborn replacement first."));
                return;
            }
        }
        else if (_base is null) return;
        string command = "/item_give " + (tab == "unique" ? _uniqueItem.Spec() : _item.Spec());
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
        string token = Runtime.Confirmations.Create("item:give", GiveKey(spec), user);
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
        if (!Runtime.Confirmations.Consume(pending.Token, "item:give", GiveKey(pending.Spec), user))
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
