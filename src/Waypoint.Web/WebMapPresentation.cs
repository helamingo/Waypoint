using System.Globalization;
using Launcher.Core;

namespace Waypoint.Web;

public sealed record WebMapMarker(string Kind, int Index, int X, int Y, string Label, string Caption, string Icon, string Brush, bool Framed = false);
public sealed record WebMapMarkerDetails(string Heading, string Coordinates, string Details, string? MarkerId = null, string? DestinationId = null);
public sealed record WebMapListEntry(string Label, string? Path, int? X, int? Y, string? Kind = null, int? Index = null);

/// <summary>Browser-side copy of the desktop's map markers, lists, marker details and area sorting. The shared map helper
/// supplies the raw generated data; this type only turns it into labels and choices the Web page can display.</summary>
public static class WebMapPresentation
{
    public static IReadOnlyList<WebMapMarker> CreateMarkers(WebMapData map, WebMapLayers layers)
    {
        var markers = new List<WebMapMarker>();
        if (layers.Markers)
        {
            var objects = map.Objects ?? [];
            var exits = map.Exits ?? [];
            for (int i = 0; i < objects.Count; i++)
            {
                var o = objects[i];
                if ((!layers.InternalMarkers && MapContent.IsInternalObject(o.Type)) || MapContent.EncounterObject(o.Type) is not null) continue;
                bool waypoint = o.Type.Equals("Metadata/MiscellaneousObjects/Waypoint", StringComparison.OrdinalIgnoreCase);
                bool crafting = o.Type.Equals("Metadata/MiscellaneousObjects/CraftRecipeUnlockMarker", StringComparison.OrdinalIgnoreCase);
                bool transition = o.Type.StartsWith("Metadata/MiscellaneousObjects/AreaTransition", StringComparison.OrdinalIgnoreCase);
                if (transition && exits.Any(e => Math.Abs(e.X - o.X) <= 4 && Math.Abs(e.Y - o.Y) <= 4)) continue;
                bool npc = o.Type.StartsWith("Metadata/NPC/", StringComparison.OrdinalIgnoreCase);
                markers.Add(new("object", i, o.X, o.Y, o.Type, Path.GetFileName(o.Type),
                    waypoint ? "pin" : crafting ? "book" : npc ? "user" : "cube",
                    npc ? "good" : waypoint ? "warn" : "accent", npc || waypoint || crafting));
            }
            var points = map.Points ?? [];
            for (int i = 0; i < points.Count; i++)
            {
                var p = points[i];
                markers.Add(new("point", i, p.X, p.Y, PointDisplay(p), PointDisplay(p), "skull", "danger"));
            }
            var entrances = map.Entrances ?? [];
            for (int i = 0; i < entrances.Count; i++)
            {
                var p = entrances[i];
                string label = L.Text("Entrance {0}", p.Number);
                if (!p.Enabled) label = L.Text("{0} (arrival only)", label);
                markers.Add(new("entrance", i, p.X, p.Y, label, label, "door", p.Enabled ? "warn" : "muted"));
            }
            for (int i = 0; i < exits.Count; i++)
            {
                var p = exits[i];
                if (!layers.InternalMarkers && p.Kind == "Unused") continue;
                string label = p.Kind == "Teleport" ? L.Text("Area teleport") : p.Kind == "Unused" ? L.Text("Unused exit") : L.Text("Entrance and exit");
                label += $" {p.Number} · {p.Destination ?? p.Label}";
                if (!p.Enabled) label = L.Text("{0} (disabled)", label);
                markers.Add(new("exit", i, p.X, p.Y, label, label,
                    p.Kind == "Teleport" ? "swap" : "door", p.Enabled && p.Kind != "Unused" ? "warn" : "muted"));
            }
        }
        if (layers.MonsterPacks)
        {
            var anchors = map.PackAnchors ?? [];
            for (int i = 0; i < anchors.Count; i++)
            {
                var p = anchors[i];
                string label = PackLabel(map, p);
                markers.Add(new("pack", i, p.X, p.Y, label, label, "group",
                    p.Rarity == "rare" ? "warn" : p.Rarity == "normal" ? "muted" : "accent"));
            }
        }
        if (layers.Encounters)
        {
            var encounters = map.Encounters ?? [];
            for (int i = 0; i < encounters.Count; i++)
            {
                var p = encounters[i];
                string label = EncounterLabel(p.Kind);
                markers.Add(new("encounter", i, p.X, p.Y, label, label, "diamond", "good", true));
            }
        }
        return markers;
    }

    public static string PointDisplay(WebMapPoint point)
    {
        string names = string.Join(" / ", (point.Bosses ?? [])
            .Select(b => string.IsNullOrWhiteSpace(b.Name) ? b.Id : b.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n)));
        return names.Length == 0 ? point.Name : point.BossesAreCandidates ? L.Text("Possible: {0}", names) : names;
    }

    static IReadOnlyList<MapSpawnPack> PackCandidates(WebMapData map, MapPackAnchor anchor) =>
        (map.MonsterPacks ?? []).Where(p => anchor.PackIds.Contains(p.Id, StringComparer.OrdinalIgnoreCase)).ToArray();

    public static string PackLabel(WebMapData map, MapPackAnchor anchor)
    {
        if (anchor.Rarity is not null) return anchor.Rarity switch
        {
            "normal" => L.Text("Normal pack anchor"),
            "magic" => L.Text("Magic pack anchor"),
            "rare" => L.Text("Rare pack anchor"),
            _ => L.Text("Monster pack")
        };
        var names = PackCandidates(map, anchor).SelectMany(p => p.Monsters)
            .Select(m => string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name).Distinct().ToArray();
        return names.Length == 0 ? L.Text("Unresolved pack anchor")
            : L.Text("Monster pack: {0}", string.Join(" / ", names.Take(2)) + (names.Length > 2 ? " …" : ""));
    }

    static IReadOnlyList<string> PackDescribe(WebMapData map, MapPackAnchor anchor, bool sourceDetails)
    {
        var details = new List<string> { L.Text("Room-authored anchor; actual monsters and positions may differ.") };
        var packs = PackCandidates(map, anchor);
        if (packs.Count == 0) details.Add(L.Text("No matching pack data is available for this anchor."));
        foreach (var pack in packs)
        {
            details.Add("");
            if (packs.Count > 1 || sourceDetails) details.Add(pack.Id);
            details.Add(L.Text("Base pack size: {0}–{1}", pack.MinCount, pack.MaxCount));
            details.Add(L.Text("Possible monsters: {0}", string.Join(" / ", pack.Monsters.Select(m => string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name).Distinct())));
            if (pack.LeaderChance > 0 && pack.LeaderCount > 0 && pack.Leaders.Count > 0)
                details.Add(L.Text("Possible pack leaders: {0}", string.Join(" / ", pack.Leaders.Select(m => string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name).Distinct())));
        }
        if (sourceDetails) { details.Add(""); details.Add(anchor.Name); details.Add(anchor.Room); }
        return details;
    }

    public static string EncounterLabel(string kind) => kind switch
    {
        "Shrine" => L.Text("Shrine"),
        "Strongbox" => L.Text("Strongbox"),
        "Torment" => L.Text("Tormented spirit"),
        "Exile" => L.Text("Rogue exile"),
        "Legion" => L.Text("Legion"),
        "Breach" => L.Text("Breach"),
        "Harbinger" => L.Text("Harbinger"),
        "Essence" => L.Text("Essence"),
        "Expedition" => L.Text("Expedition"),
        "Delirium" => L.Text("Delirium"),
        "Blight" => L.Text("Blight"),
        _ => L.Text("Encounter")
    };

    public static string? DestinationId(WebMapData map, string kind, int index) => kind switch
    {
        "exit" when index >= 0 && index < (map.Exits?.Count ?? 0) && map.Exits![index].Kind == "Entrance" => map.Exits[index].DestinationId,
        "entrance" when index >= 0 && index < (map.Entrances?.Count ?? 0) => map.Entrances![index].DestinationId,
        _ => null
    };

    public static WebMapMarkerDetails? MarkerDetails(WebMapData map, IReadOnlyList<WebMapMarker> markers, string kind, int index, bool internalMarkers)
    {
        var marker = markers.FirstOrDefault(m => m.Kind == kind && m.Index == index);
        if (marker is null) return null;
        var details = new List<string>();
        string? markerId = null;
        string heading;
        switch (kind)
        {
            case "object":
                if (index < 0 || index >= (map.Objects?.Count ?? 0)) return null;
                var obj = map.Objects![index];
                heading = obj.Type.Equals("Metadata/MiscellaneousObjects/Waypoint", StringComparison.OrdinalIgnoreCase) ? L.Text("Waypoint")
                    : obj.Type.Equals("Metadata/MiscellaneousObjects/CraftRecipeUnlockMarker", StringComparison.OrdinalIgnoreCase) ? L.Text("Crafting unlock")
                    : Path.GetFileName(obj.Type);
                markerId = obj.Type;
                details.Add(obj.Type);
                if (!string.IsNullOrWhiteSpace(obj.Model)) details.Add(obj.Model);
                break;
            case "point":
                if (index < 0 || index >= (map.Points?.Count ?? 0)) return null;
                var point = map.Points![index];
                if (point.Bosses is { Count: 1 }) markerId = point.Bosses[0].Id;
                heading = PointDisplay(point);
                if (heading != point.Name) details.Add(point.Name);
                if (point.Bosses is not null) details.AddRange(point.Bosses.Where(b => !string.IsNullOrWhiteSpace(b.Id)).Select(b => b.Id));
                if (!string.IsNullOrWhiteSpace(point.Room)) details.Add(point.Room);
                break;
            case "pack":
                if (index < 0 || index >= (map.PackAnchors?.Count ?? 0)) return null;
                var anchor = map.PackAnchors![index];
                heading = PackLabel(map, anchor);
                details.AddRange(PackDescribe(map, anchor, internalMarkers));
                if (anchor.PackIds.Count == 1) markerId = anchor.PackIds[0];
                break;
            case "encounter":
                if (index < 0 || index >= (map.Encounters?.Count ?? 0)) return null;
                var encounter = map.Encounters![index];
                heading = EncounterLabel(encounter.Kind);
                details.Add(encounter.IsObject ? L.Text("Placed encounter object; this is not live server state.")
                    : L.Text("Encounter anchor; this does not guarantee an encounter will spawn."));
                if (encounter.IsObject) { markerId = encounter.Name; details.Add(encounter.Name); }
                else if (internalMarkers) details.Add(encounter.Name);
                if (internalMarkers && !string.IsNullOrWhiteSpace(encounter.Room)) details.Add(encounter.Room);
                break;
            case "exit":
                if (index < 0 || index >= (map.Exits?.Count ?? 0)) return null;
                var exit = map.Exits![index];
                heading = exit.Kind == "Teleport" ? L.Text("Area teleport") : L.Text("Entrance and exit");
                if (!string.IsNullOrWhiteSpace(exit.Destination)) details.Add($"{exit.Destination} ({exit.DestinationId})");
                else if (!string.IsNullOrWhiteSpace(exit.Label)) details.Add(exit.Label);
                if (exit.TargetX is int tx && exit.TargetY is int ty) details.Add(L.Text("Target: {0}, {1}", tx, ty));
                if (!exit.Enabled) details.Add(L.Text("Disabled"));
                break;
            case "entrance":
                if (index < 0 || index >= (map.Entrances?.Count ?? 0)) return null;
                var entrance = map.Entrances![index];
                heading = L.Text("Entrance {0}", entrance.Number);
                if (!string.IsNullOrWhiteSpace(entrance.Destination)) details.Add($"{entrance.Destination} ({entrance.DestinationId})");
                if (!entrance.Enabled) details.Add(L.Text("Arrival only"));
                break;
            default:
                return null;
        }
        return new(heading, L.Text("Coordinates: {0}, {1}", marker.X, marker.Y), string.Join("\n", details), markerId, DestinationId(map, kind, index));
    }

    public static IReadOnlyList<WebMapListEntry> TileEntries(WebMapData map, WebMapLayers layers, string? filter)
    {
        string query = (filter ?? "").Trim();
        return (map.Catalog ?? [])
            .Where(t => layers.AllTiles || (t.Count > 0 && !MapContent.IsBlankTile(t.Path)))
            .Select(t => new WebMapListEntry($"{Path.GetFileName(t.Path)}  ({t.Count})", t.Path, null, null))
            .Where(x => query.Length == 0 || x.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (x.Path?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();
    }

    public static IReadOnlyList<WebMapListEntry> MarkerEntries(IReadOnlyList<WebMapMarker> markers, string? filter)
    {
        string query = (filter ?? "").Trim();
        return markers
            .Select(m => new WebMapListEntry(m.Caption, null, m.X, m.Y, m.Kind, m.Index))
            .Where(x => query.Length == 0 || x.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static string FormatDetails(WebMapData map)
    {
        var lines = new List<string>
        {
            L.Text("Area: {0} ({1})", map.Area, map.Id),
            L.Text("Seed: {0}", map.Seed?.ToString(CultureInfo.InvariantCulture) ?? L.Text("Unknown")),
            L.Text("Area level: {0}", map.Level?.ToString(CultureInfo.InvariantCulture) ?? L.Text("Unknown")),
            L.Text("Layout: {0} × {1} tiles", map.Width, map.Height),
            L.Text("Checkout revision: {0}", string.IsNullOrEmpty(map.CheckoutCommit) ? L.Text("Unknown") : map.CheckoutCommit),
            L.Text("Working files: {0}", map.HasTrackedChanges switch
            {
                true => L.Text("Tracked files modified"),
                false => L.Text("Tracked files unchanged"),
                _ => L.Text("Unknown")
            })
        };
        if (map.RequestedSeed is { } requested && requested != map.Seed)
            lines.Insert(2, L.Text("Requested seed: {0}", requested.ToString(CultureInfo.InvariantCulture)));
        lines.Add(L.Text("Warnings: {0}", map.Warnings is { Count: > 0 } warnings ? string.Join("; ", warnings) : L.Text("None")));
        if (map.PackWarnings is { Count: > 0 }) lines.Add(L.Text("Monster pack data unavailable or incomplete: {0}", string.Join("; ", map.PackWarnings)));
        return string.Join(Environment.NewLine, lines);
    }
}

public static class WebMapAreas
{
    public static bool Matches(WebMapArea area, string query) => query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .All(word => area.Id.Contains(word, StringComparison.OrdinalIgnoreCase) || area.Name.Contains(word, StringComparison.OrdinalIgnoreCase));

    public static WebMapArea? Resolve(IEnumerable<WebMapArea> areas, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var candidates = areas.ToList();
        return candidates.FirstOrDefault(a => a.Id.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase)
                || a.Display.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(a => Matches(a, query));
    }

    /// <summary>Runs of ASCII digits compare as numbers, everything else without case (as Windows' StrCmpLogicalW does).</summary>
    public static int Natural(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                string x = a[si..i].TrimStart('0'), y = b[sj..j].TrimStart('0');
                int byLength = x.Length.CompareTo(y.Length);
                if (byLength != 0) return byLength;
                int byDigits = string.CompareOrdinal(x, y);
                if (byDigits != 0) return byDigits;
                continue;
            }
            int c = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
            if (c != 0) return c;
            i++; j++;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }

    public static IReadOnlyList<WebMapArea> Sort(IEnumerable<WebMapArea> areas, bool byName) =>
        [.. areas.OrderBy(a => byName ? a.Name : "", byName ? StringComparer.InvariantCultureIgnoreCase : StringComparer.Ordinal)
            .ThenBy(a => a.Id, Comparer<string>.Create(Natural))];
}
