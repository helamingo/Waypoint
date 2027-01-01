using System.Text.Json;
using System.Text.Json.Serialization;

namespace Waypoint;

/// <summary>A mod on a crafted item: a Mods.dat Id, its list (implicit, explicit …) and one value per stat.</summary>
public sealed class CraftedMod
{
    public string Id { get; set; } = "";
    public string Section { get; set; } = "explicit";
    public List<int> Values { get; set; } = [];
}

/// <summary>A gem the gem crafter composed: its level and variant, and the support imbued on it (its id), when one is.</summary>
public sealed class CraftedGem
{
    public int Level { get; set; } = 1;
    public int Variant { get; set; }
    public string? Imbued { get; set; }
}

/// <summary>An item the crafter composed: what /item_give takes (the server's Agents/docs/dev/item-crafter.md), with a
/// label and when it was saved.</summary>
public sealed class CraftedItem
{
    public string Key { get; set; } = Guid.NewGuid().ToString("N");
    public string Label { get; set; } = "";
    public string Base { get; set; } = "";
    /// <summary>A unique's name as the Gateway's catalog calls it; null for normal, magic and rare items.</summary>
    public string? Unique { get; set; }
    /// <summary>The Unique crafter's corruption mode (none, vaal or volatile); saved with the item.</summary>
    public string? UniqueMode { get; set; }
    /// <summary>Whether a unique is marked Foulborn.</summary>
    public bool Foulborn { get; set; }
    public string Rarity { get; set; } = "rare";
    public int ItemLevel { get; set; } = 84;
    public int Quality { get; set; }
    /// <summary>The quality type chosen (a catalyst or chisel's id, as the catalog names it); null for the ordinary quality.</summary>
    public string? QualityType { get; set; }
    public bool Identified { get; set; } = true;
    public List<string> States { get; set; } = [];
    /// <summary>A rare's two Words.dat keys (prefix, suffix); null for a random name.</summary>
    public List<uint>? Name { get; set; }
    /// <summary>As /sockets takes them ("RRG B"); "" for none, null for what the base gets by default.</summary>
    public string? Sockets { get; set; }
    public List<CraftedMod> Mods { get; set; } = [];
    /// <summary>The level, variant and imbued support of a gem the gem crafter made; null for every other item.</summary>
    public CraftedGem? Gem { get; set; }
    public DateTime Saved { get; set; }

    public CraftedItem Copy() => JsonSerializer.Deserialize<CraftedItem>(JsonSerializer.Serialize(this, SpecJson), SpecJson)!;

    static readonly JsonSerializerOptions SpecJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The /item_give argument: one line of JSON.</summary>
    public string Spec() => Gem is { } gem ? JsonSerializer.Serialize(new
    {
        @base = Base,
        quality = Quality > 0 ? Quality : (int?)null,
        states = States.Count > 0 ? States : null,
        gem = new { level = gem.Level, variant = gem.Variant, imbued = string.IsNullOrWhiteSpace(gem.Imbued) ? null : gem.Imbued },
    }, SpecJson) : JsonSerializer.Serialize(new
    {
        @base = Base,
        unique = string.IsNullOrEmpty(Unique) ? null : Unique,
        foulborn = Foulborn ? (bool?)true : null,
        rarity = Rarity,
        itemLevel = ItemLevel,
        quality = Quality > 0 ? Quality : (int?)null,
        qualityType = Quality > 0 ? QualityType : null,
        identified = Identified ? (bool?)null : false,
        states = States.Count > 0 ? States : null,
        name = Rarity == "rare" && Name is [_, _] ? Name : null,
        sockets = Sockets,
        mods = Mods.Select(m => new { id = m.Id, section = m.Section, values = m.Values }),
    }, SpecJson);
}

