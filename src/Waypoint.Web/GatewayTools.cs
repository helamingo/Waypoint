using System.Globalization;
using System.Text.Json;
using Launcher.Core;

namespace Waypoint.Web;

/// <summary>One Gateway chat command as listed by <c>GameServer.Gateway commands</c>.</summary>
public sealed record WebChatCommand(string Name, string Usage, IReadOnlyList<string> Args)
{
    public string Short => Usage.IndexOf(" (", StringComparison.Ordinal) is int i and >= 0 ? Usage[..i] : Usage;
    public string Explanation => Usage.IndexOf(" (", StringComparison.Ordinal) is int i and >= 0 ? Usage[(i + 2)..].TrimEnd(')') : "";
    public string SearchText => $"{Name} {Usage} {string.Join(' ', Args)}";
}

public sealed record WebCommandCatalog(IReadOnlyList<WebChatCommand> Commands, DateTime BuiltUtc, string? Error = null);

public enum WebLabFeature
{
    Argus,
    TrapGauntlet,
    EscortGauntlet,
    Puzzle,
    Darkshrine,
    SilverKey,
    SilverCache,
    GoldKey,
    GoldDoor,
    Reliquary,
    SecretPassage,
}

public sealed record WebLabSecret(string Id, string Name, int Number)
{
    public WebLabFeature? Feature => WebLabyrinth.FeatureOf(Id);
}

public sealed record WebLabRoom(int Index, string? Area, string? Name, int Slot, int Place, double X, double Y,
    IReadOnlyList<int> Links, IReadOnlyList<WebLabSecret> Secrets, int Izaro)
{
    public int Number { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Area ?? $"#{Index}" : Name;
}

public sealed class WebLabTier(int tier, string name, IReadOnlyList<WebLabRoom> rooms)
{
    public int Tier { get; } = tier;
    public string Name { get; } = name;
    public IReadOnlyList<WebLabRoom> Rooms { get; } = rooms;

    /// <summary>The rooms on a shortest way from the first room to the last (every one when several are as short), and
    /// the connections between them, each as (lower index, higher index).</summary>
    public (HashSet<int> Rooms, HashSet<(int From, int To)> Links, int Length) ShortestWay()
    {
        if (Rooms.Count == 0) return ([], [], 0);
        int last = Rooms.Count - 1;
        int[] from = Distances(0), to = Distances(last);
        int length = from[last];
        var onWay = new HashSet<int>();
        var links = new HashSet<(int From, int To)>();
        if (length < 0) return (onWay, links, 0);
        for (int i = 0; i < Rooms.Count; i++)
        {
            if (from[i] < 0 || to[i] < 0 || from[i] + to[i] != length) continue;
            onWay.Add(i);
            foreach (int l in Neighbours(i))
                if (from[l] == from[i] + 1 && to[l] == to[i] - 1)
                    links.Add((Math.Min(i, l), Math.Max(i, l)));
        }
        return (onWay, links, length + 1);
    }

    IEnumerable<int> Neighbours(int room) => Rooms[room].Links.Where(l => l >= 0 && l < Rooms.Count)
        .Concat(Rooms.Where(r => r.Links.Contains(room)).Select(r => r.Index)).Distinct();

    int[] Distances(int start)
    {
        var distance = Enumerable.Repeat(-1, Rooms.Count).ToArray();
        var queue = new Queue<int>();
        distance[start] = 0;
        queue.Enqueue(start);
        while (queue.TryDequeue(out int room))
            foreach (int next in Neighbours(room))
                if (distance[next] < 0) { distance[next] = distance[room] + 1; queue.Enqueue(next); }
        return distance;
    }

    public IReadOnlyList<int> Holding(WebLabFeature feature) =>
        [.. Rooms.Where(r => r.Secrets.Any(s => s.Feature == feature)).Select(r => r.Number).Order()];

    /// <summary>Distinct room-to-room connections in the tier, each as (lower index, higher index).</summary>
    public IReadOnlyList<(int From, int To)> Links()
    {
        var pairs = new SortedSet<(int From, int To)>();
        foreach (var room in Rooms)
            foreach (int other in room.Links)
                if (other >= 0 && other < Rooms.Count && other != room.Index)
                    pairs.Add((Math.Min(room.Index, other), Math.Max(room.Index, other)));
        return [.. pairs];
    }

    public IReadOnlyList<(int Fight, IReadOnlyList<string> Mechanics)> IzaroFights() =>
        [.. Rooms.Where(r => r.Izaro > 0).OrderBy(r => r.Izaro).Select(r => (r.Izaro,
            (IReadOnlyList<string>)[.. r.Secrets.Where(s => s.Feature is null).Select(s => WebLabyrinth.Mechanic(s.Id)).Distinct()]))];
}

public sealed record WebLabDay(uint Seed, DateOnly? Date, IReadOnlyList<WebLabTier> Tiers);
public sealed record WebLabResult(WebLabDay? Day, string? Error = null);

public sealed record WebCrafterStatus(bool Available, bool GatewayBuilt, bool WaypointToolsInstalled, bool WaypointToolsLoaded, string? Error = null);

public sealed record WebCrafterCatalogResult(CrafterCatalog? Catalog, DateTime BuiltUtc, string? Error = null);

public sealed record WebItemGiveResult(bool Ok, string Message);

public sealed record WebCraftedItemsResult(IReadOnlyList<CraftedItem> Items, string? Error = null);

/// <summary>Parsers and labels for the Gateway's command and Labyrinth listing modes.</summary>
public static class WebLabyrinth
{
    public static WebLabDay Parse(string jsonLines)
    {
        uint seed = 0;
        DateOnly? date = null;
        var names = new SortedDictionary<int, string>();
        var rooms = new Dictionary<int, List<WebLabRoom>>();
        foreach (string line in jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{')) continue;
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            string type = Text(root, "type") ?? throw new JsonException("Labyrinth line has no type.");
            switch (type)
            {
                case "day":
                    seed = root.TryGetProperty("seed", out var seedValue) && seedValue.TryGetUInt32(out uint parsedSeed) ? parsedSeed : 0;
                    if (Text(root, "date") is { } day && DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
                        date = parsedDate;
                    break;
                case "tier":
                    int tier = Int(root, "tier");
                    names[tier] = Text(root, "name") ?? "";
                    break;
                case "room":
                    int roomTier = Int(root, "tier");
                    if (!rooms.TryGetValue(roomTier, out var list)) rooms[roomTier] = list = [];
                    list.Add(new WebLabRoom(
                        Int(root, "index"), Text(root, "area"), Text(root, "name"),
                        Int(root, "slot"), Int(root, "place"), Number(root, "x"), Number(root, "y"),
                        Ints(root, "links"), Secrets(root), root.TryGetProperty("izaro", out var izaro) && izaro.TryGetInt32(out int fight) ? fight : 0));
                    break;
            }
        }
        var tiers = new List<WebLabTier>();
        foreach (var (tier, name) in names)
        {
            var list = rooms.GetValueOrDefault(tier, []).OrderBy(r => r.Index).ToList();
            int number = 1;
            foreach (var room in list.OrderBy(r => r.Slot).ThenBy(r => r.X).ThenBy(r => r.Y)) room.Number = number++;
            tiers.Add(new WebLabTier(tier, name, list));
        }
        return new WebLabDay(seed, date, tiers);
    }

    static IReadOnlyList<WebLabSecret> Secrets(JsonElement root)
    {
        if (!root.TryGetProperty("secrets", out var secrets) || secrets.ValueKind != JsonValueKind.Array) return [];
        return [.. secrets.EnumerateArray().Where(IsObject).Select(s => new WebLabSecret(
            Text(s, "id") ?? "", Text(s, "name") ?? "", s.TryGetProperty("number", out var n) && n.TryGetInt32(out int number) ? number : 0))];
    }

    static IReadOnlyList<int> Ints(JsonElement root, string name) =>
        !root.TryGetProperty(name, out var items) || items.ValueKind != JsonValueKind.Array
            ? []
            : [.. items.EnumerateArray().Select(item => item.TryGetInt32(out int value) ? value : -2)];

    static bool IsObject(JsonElement value) => value.ValueKind == JsonValueKind.Object;
    static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    static int Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out int number) ? number : throw new JsonException($"Labyrinth line has no integer {name}.");
    static double Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetDouble(out double number) ? number : throw new JsonException($"Labyrinth line has no number {name}.");

    public static WebLabFeature? FeatureOf(string id) => id switch
    {
        "Argus" => WebLabFeature.Argus,
        "Gauntlet" => WebLabFeature.TrapGauntlet,
        "Payload" => WebLabFeature.EscortGauntlet,
        "Puzzle" => WebLabFeature.Puzzle,
        "Hidden" => WebLabFeature.Darkshrine,
        "SilverKey" => WebLabFeature.SilverKey,
        "SilverDoorReward" => WebLabFeature.SilverCache,
        "GoldKey" => WebLabFeature.GoldKey,
        "GoldDoor" or "GoldDoorModal" => WebLabFeature.GoldDoor,
        "Trinket" => WebLabFeature.Reliquary,
        "SecretPassage" => WebLabFeature.SecretPassage,
        _ => null,
    };

    public static IReadOnlyList<WebLabFeature> Features { get; } =
    [
        WebLabFeature.Argus, WebLabFeature.TrapGauntlet, WebLabFeature.EscortGauntlet, WebLabFeature.Puzzle,
        WebLabFeature.Darkshrine, WebLabFeature.SilverKey, WebLabFeature.SilverCache, WebLabFeature.GoldKey,
        WebLabFeature.GoldDoor, WebLabFeature.Reliquary, WebLabFeature.SecretPassage,
    ];

    public static string FeatureLabel(WebLabFeature feature) => feature switch
    {
        WebLabFeature.Argus => L.Text("Argus"),
        WebLabFeature.TrapGauntlet => L.Text("Trap gauntlet"),
        WebLabFeature.EscortGauntlet => L.Text("Escort gauntlet"),
        WebLabFeature.Puzzle => L.Text("Switch puzzle"),
        WebLabFeature.Darkshrine => L.Text("Darkshrine"),
        WebLabFeature.SilverKey => L.Text("Silver key"),
        WebLabFeature.SilverCache => L.Text("Silver cache"),
        WebLabFeature.GoldKey => L.Text("Gold key"),
        WebLabFeature.GoldDoor => L.Text("Gold door"),
        WebLabFeature.Reliquary => L.Text("Forgotten Reliquary"),
        _ => L.Text("Secret passage"),
    };

    /// <summary>An Izaro mechanic's name from its Id (the "2" companion of a mechanic keeps the same name).</summary>
    public static string Mechanic(string id)
    {
        string key = id.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        foreach (string tier in (string[])["Normal", "Cruel", "Merciless", "Endgame"])
            if (key.EndsWith(tier, StringComparison.Ordinal)) key = key[..^tier.Length];
        return key switch
        {
            "Lieutenants" => L.Text("Lieutenants"),
            "Gargoyles" => L.Text("Gargoyles"),
            "PowerSymbols" => L.Text("Power symbols"),
            "ToggleStatues" => L.Text("Toggle statues"),
            "PowerPylons" => L.Text("Fonts"),
            "Elemental" => L.Text("Elemental orbs"),
            "Portals" => L.Text("Guardian portals"),
            "ChronoStatues" => L.Text("Chrono statues"),
            "Pedestals" => L.Text("Pedestals"),
            "ChargeDisruptors" => L.Text("Charge disruptors"),
            "BossFriend" => L.Text("A second boss"),
            _ => key,
        };
    }
}

public static class WebGatewayCommands
{
    /// <summary>One {"name", "usage", "args"} JSON object per line; non-JSON log lines are ignored.</summary>
    public static IReadOnlyList<WebChatCommand> Parse(string jsonLines)
    {
        var commands = new List<WebChatCommand>();
        foreach (string line in jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{')) continue;
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;
            string? name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            string? usage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || usage is null) continue;
            string[] args = root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array
                ? [.. a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(s => s.Length > 0)]
                : [];
            commands.Add(new WebChatCommand(name.Trim(), usage, args));
        }
        return commands.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

public sealed record WebServicePerformance(string Name, int ProcessId, bool Running, double CpuPercent, double MemoryMb,
    int Threads, TimeSpan Uptime, int[] Ports);
