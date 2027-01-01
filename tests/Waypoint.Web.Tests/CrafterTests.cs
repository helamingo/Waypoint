using System.Text.Json.Nodes;
using Waypoint;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class CrafterTests
{
    const string Lines = """
        {"type":"class","id":"Ring","name":"Rings"}
        {"type":"pool","id":0,"mods":["IncreasedLife6","IncreasedLife7","ReducedMana1"]}
        [gateway] catalogs: 1 line that is not JSON
        {"type":"mod","id":"IncreasedLife6","name":"Robust","generation":1,"domain":1,"level":36,"families":[0],"tags":["life"],"stats":[{"id":"base_maximum_life","min":80,"max":99}]}
        {"type":"mod","id":"IncreasedLife7","name":"Virile","generation":1,"domain":1,"level":44,"families":[0],"tags":["life"],"stats":[{"id":"base_maximum_life","min":100,"max":114}]}
        {"type":"mod","id":"ReducedMana1","name":"","generation":2,"domain":1,"level":1,"families":[1],"tags":[],"stats":[{"id":"mana_+%","min":-20,"max":-10},{"id":"mana_regeneration_rate_per_minute","min":60,"max":90}]}
        {"type":"base","id":"Metadata/Items/Rings/Ring1","name":"Iron Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0}
        {"type":"desc","stats":["base_maximum_life"],"variants":[{"when":["#"],"text":"{0:+d} to maximum Life","handlers":[]}]}
        {"type":"desc","stats":["mana_+%"],"variants":[{"when":["1|#"],"text":"{0}% increased maximum Mana","handlers":[]},{"when":["#|-1"],"text":"{0}% reduced maximum Mana","handlers":[["negate",1]]}]}
        {"type":"desc","stats":["mana_regeneration_rate_per_minute"],"variants":[{"when":["!0"],"text":"Regenerate {0} Mana per second","handlers":[["per_minute_to_per_second",1]]}]}
        {"type":"word","list":1,"key":4053401100,"text":"Dire"}
        {"type":"quality","id":"Fire","name":"Fire Catalyst (fire)","item":"Catalyst","tags":["life"],"raises":["prefix"]}
        {"type":"unique","name":"Test Unique","base":"Metadata/Items/Rings/Ring1","class":"Ring","itemLevel":68,"states":[],"fractured":0,"volatile":true,"mods":[{"id":"IncreasedLife7","section":"explicit","values":[107],"ranges":[[100,114]]}]}
        """;

    [Fact]
    public void Gateway_crafter_catalog_parses_models_and_mod_lines()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        var ring = Assert.Single(catalog.Bases);
        Assert.Equal("Rings", catalog.Classes["Ring"]);
        Assert.Equal("Iron Ring", ring.Name);
        Assert.Equal(3, catalog.Pool(ring, "pool").Count);
        var life = catalog.Mods["IncreasedLife7"];
        Assert.Equal(["+(100-114) to maximum Life"], catalog.Lines(life));
        Assert.Equal(["+105 to maximum Life"], catalog.Lines(life, [105]));
        Assert.Equal(1, catalog.Tier(0, life));
        Assert.Equal(2, catalog.Tier(0, catalog.Mods["IncreasedLife6"]));
        var unique = Assert.Single(catalog.Uniques);
        Assert.True(unique.Volatile);
        Assert.Equal("Test Unique", unique.Name);
        Assert.Single(catalog.Qualities);
    }

    [Fact]
    public void Crafted_item_spec_matches_item_give_json()
    {
        var item = new CraftedItem
        {
            Base = "Metadata/Items/Rings/Ring1",
            Rarity = "rare",
            ItemLevel = 84,
            Quality = 20,
            QualityType = "Fire",
            States = ["corrupted"],
            Name = [4053401100, 1222507149],
            Sockets = "R-R G",
            Mods = [new CraftedMod { Id = "IncreasedLife7", Section = "explicit", Values = [107] }],
            Saved = DateTime.UtcNow,
        };
        var json = JsonNode.Parse(item.Spec())!.AsObject();
        Assert.Equal("Metadata/Items/Rings/Ring1", (string?)json["base"]);
        Assert.Equal("rare", (string?)json["rarity"]);
        Assert.Equal(84, (int?)json["itemLevel"]);
        Assert.Equal(20, (int?)json["quality"]);
        Assert.Equal("Fire", (string?)json["qualityType"]);
        Assert.Equal("R-R G", (string?)json["sockets"]);
        Assert.Equal("corrupted", (string?)json["states"]![0]);
        Assert.Equal(4053401100u, (uint?)json["name"]![0]);
        Assert.Equal("IncreasedLife7", (string?)json["mods"]![0]!["id"]);
        Assert.Equal(107, (int?)json["mods"]![0]!["values"]![0]);
        Assert.Null(json["unique"]);
        Assert.Null(json["identified"]);

        var unique = new CraftedItem
        {
            Base = "Metadata/Items/Rings/Ring1",
            Unique = "Test Unique",
            Rarity = "unique",
            ItemLevel = 68,
            Identified = false,
            Foulborn = true,
            Mods = [new CraftedMod { Id = "IncreasedLife7", Section = "explicit", Values = [107] }],
        };
        var uniqueJson = JsonNode.Parse(unique.Spec())!.AsObject();
        Assert.Equal("Test Unique", (string?)uniqueJson["unique"]);
        Assert.True((bool?)uniqueJson["foulborn"]);
        Assert.False((bool?)uniqueJson["identified"]);
        Assert.Null(uniqueJson["quality"]);
        Assert.Null(uniqueJson["name"]);
    }

    [Fact]
    public void Unique_crafting_volatile_range_and_values_are_bounded()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        var mod = catalog.Mods["IncreasedLife7"];
        Assert.Equal((78, 139), UniqueCrafting.VolatileRange(mod, mod.Stats[0], (100, 114)));
        Assert.Equal(107, UniqueCrafting.VolatileValue(100, 107));
        var unique = Assert.Single(catalog.Uniques);
        var rolled = UniqueCrafting.RollVolatile(unique, catalog.Mods, new Random(1234), unique.Mods.Select(m => new CraftedMod { Id = m.Id, Section = m.Section, Values = [.. m.Values] }).ToList());
        var explicitMod = Assert.Single(rolled);
        Assert.Equal("IncreasedLife7", explicitMod.Id);
        Assert.InRange(explicitMod.Values[0], 78, 140);
    }

    [Fact]
    public void Item_import_reads_a_Path_of_Building_item_and_reports_left_out_lines()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + """{"type":"word","list":2,"key":1222507149,"text":" Abyss"}""");
        var read = ItemImport.Read("""
            Rarity: RARE
            Dire Abyss
            Iron Ring
            Crafted: true
            Prefix: {range:0}IncreasedLife7
            Suffix: None
            Item Level: 70
            Implicits: 0
            {tags:life}{prefix}+100 to maximum Life
            15% reduced maximum Mana
            Regenerate 1.2 Mana per second
            {crafted}Has no modifier in the crafter
            Corrupted
            """, catalog);
        var item = read.Item;
        Assert.Equal(("Metadata/Items/Rings/Ring1", "rare", 70, "Dire Abyss"), (item.Base, item.Rarity, item.ItemLevel, item.Label));
        Assert.Equal([4053401100u, 1222507149u], item.Name);
        Assert.Equal(["corrupted"], item.States);
        Assert.Equal(["IncreasedLife7", "ReducedMana1"], item.Mods.Select(m => m.Id));
        Assert.Equal([100], item.Mods[0].Values);
        Assert.Equal(["15% reduced maximum Mana", "Regenerate 1.2 Mana per second"], catalog.Lines(catalog.Mods["ReducedMana1"], item.Mods[1].Values));
        Assert.Equal(["{crafted}Has no modifier in the crafter"], read.Unmatched.Select(l => l.Text.Trim()));
        Assert.Equal([130], ItemImport.Read("Rarity: MAGIC\nIron Ring\nImplicits: 0\n+130 to maximum Life", catalog).Item.Mods.Single().Values);
        Assert.Equal(0, Assert.Throws<ImportException>(() => ItemImport.Read("Doedre's Damning\nIron Ring\nImplicits: 0", catalog)).Line);
    }

    [Fact]
    public void Crafter_language_overrides_display_names_lines_and_stat_labels()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        var ring = Assert.Single(catalog.Bases);
        var life = catalog.Mods["IncreasedLife7"];
        var display = CrafterLanguage.Parse(catalog, [
            """{"type":"class","id":"Ring","name":"Кольца"}""",
            """{"type":"base","id":"Metadata/Items/Rings/Ring1","name":"Железное кольцо"}""",
            """{"type":"mod","id":"IncreasedLife7","name":"Бодрый"}""",
            """{"type":"word","list":1,"key":4053401100,"text":"Лютый"}""",
            """{"type":"desc","stats":["base_maximum_life"],"variants":[{"when":["#"],"text":"{0:+d} к максимуму здоровья","handlers":[]}]}""",
        ]);
        Assert.Equal("Кольца", display.ClassName("Ring"));
        Assert.Equal("Железное кольцо", display.BaseName(ring));
        Assert.Equal("Бодрый", display.ModName(life));
        Assert.Equal("Лютый", display.WordText(Assert.Single(catalog.Words)));
        Assert.Equal(["+105 к максимуму здоровья"], display.Lines(life, [105]));
        Assert.Equal("+(100-114) к максимуму здоровья", display.StatLabel(life.Stats[0]));
        Assert.True(CrafterLanguage.HasBundledCatalog("zh-CN"));
        Assert.False(CrafterLanguage.HasBundledCatalog("ru"));
    }

    [Fact]
    public void Custom_item_catalog_translation_file_is_validated_and_overrides_the_display_catalog()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        string folder = Directory.CreateTempSubdirectory("waypoint-web-crafter-lang-").FullName;
        try
        {
            string source = Path.Combine(folder, "custom.jsonl");
            File.WriteAllText(source, """
                {"type":"class","id":"Ring","name":"Кольца"}
                {"type":"base","id":"Metadata/Items/Rings/Ring1","name":"Железное кольцо"}
                {"type":"mod","id":"IncreasedLife7","name":"Бодрый"}
                """);
            Assert.Equal(3, CrafterLanguage.ImportFile(source, "ru", folder));
            Assert.True(File.Exists(CrafterLanguage.LocalPath("ru", folder)));
            var display = CrafterLanguage.Load(catalog, "ru", folder);
            Assert.Equal("Кольца", display.ClassName("Ring"));
            Assert.Equal("Железное кольцо", display.BaseName(Assert.Single(catalog.Bases)));
            Assert.Equal("Бодрый", display.ModName(catalog.Mods["IncreasedLife7"]));

            string bad = Path.Combine(folder, "bad.jsonl");
            File.WriteAllText(bad, "{\"type\":\"unknown\",\"id\":\"x\"}\n");
            Assert.Throws<InvalidDataException>(() => CrafterLanguage.ImportFile(bad, "ru", folder));
            File.WriteAllText(bad, "");
            Assert.Throws<InvalidDataException>(() => CrafterLanguage.ImportFile(bad, "ru", folder));
            Assert.Equal("Кольца", CrafterLanguage.Load(catalog, "ru", folder).ClassName("Ring"));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void Custom_translation_language_tags_are_canonicalized_and_load_errors_are_reported()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        string folder = Directory.CreateTempSubdirectory("waypoint-web-crafter-lang-").FullName;
        try
        {
            string source = Path.Combine(folder, "custom.jsonl");
            File.WriteAllText(source, """{"type":"class","id":"Ring","name":"Кольца"}""");
            Assert.Equal(1, CrafterLanguage.ImportFile(source, "ru-RU", folder));
            Assert.True(File.Exists(CrafterLanguage.LocalPath("ru", folder)));
            Assert.False(File.Exists(Path.Combine(folder, "localization", "crafter.ru-RU.jsonl")));

            var display = CrafterLanguage.Load(catalog, "ru-RU", folder, out string? error);
            Assert.Null(error);
            Assert.Equal("Кольца", display.ClassName("Ring"));
            Assert.True(CrafterLanguage.HasBundledCatalog("zh-SG"));

            File.WriteAllText(CrafterLanguage.LocalPath("ru", folder), "{not json");
            var fallback = CrafterLanguage.Load(catalog, "ru", folder, out error);
            Assert.NotNull(error);
            Assert.Equal("Rings", fallback.ClassName("Ring"));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void Item_give_spec_validation_accepts_the_crafted_contract_and_rejects_bad_fields()
    {
        string valid = new CraftedItem
        {
            Base = "Metadata/Items/Rings/Ring1",
            Rarity = "rare",
            ItemLevel = 84,
            Quality = 20,
            QualityType = "Fire",
            States = ["corrupted"],
            Name = [4053401100, 1222507149],
            Sockets = "R-R G",
            Mods = [new CraftedMod { Id = "IncreasedLife7", Section = "explicit", Values = [107] }],
        }.Spec();
        Assert.Null(WebRuntime.ValidateItemSpec(valid, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(4053401100u, (uint?)parsed!["name"]![0]);
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"type":"unique","name":"x"}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"Metadata/Items/Rings/Ring1","rarity":"rare","mods":[{"id":"x","section":"implicit","values":["7"]}]}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"x","rarity":"legendary"}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"x","rarity":"unique"}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"x","rarity":"rare","extra":1}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("not json", out _));
    }

    [Fact]
    public void Item_give_gem_spec_validation_accepts_gems_and_rejects_unsupported_fields()
    {
        var gem = new CraftedItem
        {
            Base = "Metadata/Items/Gems/SkillGemFireball",
            Quality = 23,
            States = ["corrupted"],
            Gem = new CraftedGem { Level = 21, Variant = 0, Imbued = "Metadata/Items/Gems/SupportGemAddedFireDamage" },
        };
        string spec = gem.Spec();
        var json = JsonNode.Parse(spec)!.AsObject();
        Assert.Null(json["rarity"]);
        Assert.Equal(21, (int?)json["gem"]!["level"]);
        Assert.Equal(23, (int?)json["quality"]);
        Assert.Equal("Metadata/Items/Gems/SupportGemAddedFireDamage", (string?)json["gem"]!["imbued"]);
        Assert.Null(WebRuntime.ValidateItemSpec(spec, out var parsed));
        Assert.NotNull(parsed);
        Assert.Null(WebRuntime.ValidateItemSpec("""{"base":"Metadata/Items/Gems/SkillGemFireball","gem":{"level":21}}""", out _));
        Assert.Null(WebRuntime.ValidateItemSpec("""{"base":"Metadata/Items/Gems/SkillGemFireball","quality":0,"states":["mirrored"],"gem":{"level":1,"variant":0}}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"Metadata/Items/Gems/SkillGemFireball","rarity":"normal","gem":{"level":21}}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"Metadata/Items/Gems/SkillGemFireball","quality":24,"gem":{"level":21}}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"Metadata/Items/Gems/SkillGemFireball","mods":[],"gem":{"level":21}}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"Metadata/Items/Gems/SkillGemFireball","gem":{"level":0}}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"Metadata/Items/Gems/SkillGemFireball","gem":{"variant":-1}}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"Metadata/Items/Gems/SkillGemFireball","gem":{"extra":1}}""", out _));
        Assert.NotNull(WebRuntime.ValidateItemSpec("""{"base":"Metadata/Items/Gems/SkillGemFireball","gem":"x"}""", out _));
    }
}
