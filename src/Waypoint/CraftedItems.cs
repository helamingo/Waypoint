using System.Text.Json;

namespace Waypoint;

/// <summary>The crafter's saved items, in %LOCALAPPDATA%\Waypoint\crafted-items.json beside the settings: Waypoint's own
/// file, never in the checkout. The item model itself is shared with Waypoint Web in Launcher.Core.</summary>
static class CraftedItems
{
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public const string DefaultFile = "crafted-items.json";
    public const string UniqueFile = "unique-crafted-items.json";

    static string File(string fileName) => Path.Combine(Settings.Home, fileName);

    public static List<CraftedItem> Load(string fileName = DefaultFile)
    {
        string file = File(fileName);
        try { return System.IO.File.Exists(file) ? JsonSerializer.Deserialize<List<CraftedItem>>(System.IO.File.ReadAllText(file), Json) ?? [] : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    public static void Save(IEnumerable<CraftedItem> items, string fileName = DefaultFile)
    {
        string file = File(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";
        System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(items.ToList(), Json));
        System.IO.File.Move(temp, file, overwrite: true);
    }
}
