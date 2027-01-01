using System.Net;
using System.Text;
using System.Text.Json;
using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebMapViewerTests
{
    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    static WebRuntime RuntimeWith(string repo, string data, out AuditLog audit)
    {
        audit = new AuditLog(data);
        return new WebRuntime(WebOptions.Parse(["--repo", repo, "--data", data, "--listen", "http://127.0.0.1:0"]), audit);
    }

    [Fact]
    public async Task Status_reports_missing_checkout_files_and_lists_areas_with_topology()
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        string data = Path.Combine(root.Path, "data");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(data);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = RuntimeWith(repo, data, out _);
            var missing = await runtime.MapStatusAsync();
            Assert.False(missing.Available);
            Assert.Contains("terrain generator", missing.Reason);
            Assert.Empty(missing.Areas);

            Directory.CreateDirectory(Path.Combine(repo, "src", "GameServer.Data", "Terrain", "Generation"));
            Directory.CreateDirectory(Path.Combine(repo, "data", "tables"));
            File.WriteAllText(Path.Combine(repo, "src", "GameServer.Data", "GameServer.Data.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(repo, "src", "GameServer.Data", "Terrain", "Generation", "LevelGenerator.cs"), "// test");
            File.WriteAllText(Path.Combine(repo, "src", "GameServer.Data", "Terrain", "Generation", "AreaExits.cs"), "// test");
            File.WriteAllBytes(Path.Combine(repo, "data", "game-files.zip"), []);
            File.WriteAllText(Path.Combine(repo, "data", "tables", "WorldAreas.json"), """
                [
                  {"id":"MapWorlds10","name":"Arena","areaLevel":70,"topologiesKeys":[1]},
                  {"id":"MapWorlds2","name":"Beach","areaLevel":68,"topologiesKeys":[2]},
                  {"id":"Hideout","name":"Hideout","areaLevel":1,"topologiesKeys":[]},
                  {"id":"NoLevel","name":"No Level","topologiesKeys":[3]}
                ]
                """);
            var status = await runtime.MapStatusAsync();
            Assert.True(status.Available);
            Assert.Null(status.Reason);
            Assert.Equal(3, status.Areas.Count);
            Assert.DoesNotContain(status.Areas, a => a.Id == "Hideout");
            Assert.Equal(68, status.Areas.Single(a => a.Id == "MapWorlds2").AreaLevel);
            Assert.Null(status.Areas.Single(a => a.Id == "NoLevel").AreaLevel);
            Assert.Equal("Beach  (MapWorlds2)", status.Areas.Single(a => a.Id == "MapWorlds2").Display);

            var byId = WebMapAreas.Sort(status.Areas, byName: false);
            Assert.Equal(["MapWorlds2", "MapWorlds10", "NoLevel"], byId.Select(a => a.Id));
            var byName = WebMapAreas.Sort(status.Areas, byName: true);
            Assert.Equal(["Arena", "Beach", "No Level"], byName.Select(a => a.Name));
            Assert.True(WebMapAreas.Matches(status.Areas[0], "arena 10"));
            Assert.False(WebMapAreas.Matches(status.Areas[0], "arena beach"));
            Assert.Equal("MapWorlds2", WebMapAreas.Resolve(status.Areas, "MapWorlds2")?.Id);
            Assert.Equal("Beach  (MapWorlds2)", WebMapAreas.Resolve(status.Areas, "Beach  (MapWorlds2)")?.Display);
            Assert.Equal("Arena", WebMapAreas.Resolve(status.Areas, "are")?.Name);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Generate_parses_helper_response_and_reports_errors_and_cancellation()
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        string data = Path.Combine(root.Path, "data");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(data);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = RuntimeWith(repo, data, out _);
            int calls = 0;
            string? lastUrl = null;
            const string body = """
                {
                  "area":"Beach","id":"MapWorlds2","seed":42,"requestedSeed":7,"level":68,"width":2,"height":1,
                  "tiles":[{"x":0,"y":0,"path":"Tiles/Beach.tdt","orientation":1,"height":2,"ox":3,"oy":4},
                           {"x":1,"y":0,"path":"Tiles/Blank.tdt"}],
                  "walkWidth":2,"walkHeight":1,"walk":"Ag==",
                  "catalog":[{"path":"Tiles/Beach.tdt","count":1}],
                  "objects":[{"x":1,"y":2,"type":"Metadata/MiscellaneousObjects/Waypoint"}],
                  "points":[{"x":3,"y":4,"name":"mapboss","bosses":[{"id":"b1","name":"Boss"}],"bossesAreCandidates":false}],
                  "packAnchors":[{"x":5,"y":6,"name":"rare","room":"room","packIds":[]}],
                  "monsterPacks":[],
                  "encounters":[{"x":7,"y":8,"kind":"Shrine","name":"shrine","isObject":true}],
                  "exits":[{"x":9,"y":10,"kind":"Entrance","number":2,"enabled":true,"destination":"Arena","destinationId":"MapWorlds10"}],
                  "entrances":[{"x":11,"y":12,"number":2,"enabled":false}],
                  "warnings":["doodad"],
                  "packWarnings":["packs"]
                }
                """;
            runtime.MapBackendOverride = _ =>
            {
                calls++;
                var client = new HttpClient(new StubHandler(request =>
                {
                    lastUrl = request.RequestUri?.ToString();
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    };
                }));
                return Task.FromResult(("http://helper.test", client));
            };
            var ok = await runtime.GenerateMapAsync("MapWorlds2", 7, 68);
            Assert.Null(ok.Error);
            Assert.NotNull(ok.Map);
            var map = ok.Map!;
            Assert.Equal(1, calls);
            Assert.Equal("http://helper.test/api/map?id=MapWorlds2&seed=7&level=68", lastUrl);
            Assert.Equal("Beach", map.Area);
            Assert.Equal(42u, map.Seed);
            Assert.Equal(7u, map.RequestedSeed);
            Assert.Equal(68, map.Level);
            Assert.Equal([2], map.Walk);
            Assert.Equal(2, map.Tiles!.Count);
            Assert.Equal(3, map.Tiles[0].Ox);
            Assert.Single(map.Catalog!);
            Assert.Equal("Boss", map.Points![0].Bosses![0].Name);
            Assert.Equal("Shrine", map.Encounters![0].Kind);
            Assert.Equal("MapWorlds10", map.Exits![0].DestinationId);
            Assert.Equal(["doodad"], map.Warnings);

            var empty = await runtime.GenerateMapAsync("MapWorlds2", 7, null);
            Assert.Null(empty.Error);
            Assert.Equal("http://helper.test/api/map?id=MapWorlds2&seed=7", lastUrl);

            runtime.MapBackendOverride = _ =>
            {
                calls++;
                var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"error\":\"Unknown area\"}", Encoding.UTF8, "application/json")
                }));
                return Task.FromResult(("http://helper.test", client));
            };
            var unknown = await runtime.GenerateMapAsync("Nope", 1, null);
            Assert.Null(unknown.Map);
            Assert.Equal("Unknown area", unknown.Error);
            Assert.Equal(3, calls);

            var badArea = await runtime.GenerateMapAsync("  ", 1, null);
            Assert.Equal("Select an area.", badArea.Error);
            var badLevel = await runtime.GenerateMapAsync("MapWorlds2", 1, 0);
            Assert.Equal("Enter a valid seed and area level.", badLevel.Error);
            Assert.Equal(3, calls);

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            var stopped = await runtime.GenerateMapAsync("MapWorlds2", 1, null, canceled.Token);
            Assert.True(stopped.Cancelled);
            Assert.Null(stopped.Map);
            Assert.Null(stopped.Error);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public void Presentation_creates_markers_details_lists_and_format_details()
    {
        var map = new WebMapData(
            Area: "Beach", Id: "MapWorlds2", Width: 4, Height: 3, WalkWidth: 2, WalkHeight: 2, Walk: [2, 2, 2, 2],
            Tiles: [new(0, 0, "Tiles/Beach.tdt", 1, 2), new(1, 0, "Tiles/Blank.tdt")],
            Catalog: [new("Tiles/Beach.tdt", 1), new("Tiles/Blank.tdt", 1), new("Tiles/Unused.tdt", 0)],
            Exits:
            [
                new(20, 30, "Entrance", 2, "Arena", null, "MapWorlds10", null, null, true),
                new(10, 10, "Teleport", 0, null, null, null, 50, 60, true),
                new(5, 5, "Unused", 0, null, null, null, null, null, false)
            ],
            Entrances: [new(7, 8, 2, "Arena", "MapWorlds10", false)],
            Objects:
            [
                new(1, 2, "Metadata/MiscellaneousObjects/Waypoint"),
                new(2, 3, "Metadata/NPC/Test"),
                new(3, 4, "Metadata/MiscellaneousObjects/CraftRecipeUnlockMarker"),
                new(21, 31, "Metadata/MiscellaneousObjects/AreaTransition"),
                new(50, 50, "Metadata/MiscellaneousObjects/AreaTransition"),
                new(8, 9, "Metadata/Critters/X"),
                new(9, 10, "Metadata/Shrines/Shrine")
            ],
            Points: [new(11, 12, "mapboss", "room", [new WebMapBoss("b1", "Beach Boss")], false)],
            PackAnchors: [new(13, 14, "%area%-1", "room", ["MapWorlds2-torch"], "rare")],
            MonsterPacks: [new MapSpawnPack("MapWorlds2-torch", 1, 2, [new MapSpawnMonster("m1", "Skeleton")], [], 0, 0)],
            Encounters: [new MapEncounterAnchor(15, 16, "Shrine", "shrine", "room", true)],
            Seed: 7, RequestedSeed: 5, Level: 68, Warnings: ["doodad"], PackWarnings: ["MonsterPacks.json"],
            CheckoutCommit: "abc123", HasTrackedChanges: true);

        var all = new WebMapLayers(true, true, true, true, true, true, true, true);
        var markers = WebMapPresentation.CreateMarkers(map, all);
        Assert.Equal(12, markers.Count);
        var waypoint = markers.Single(m => m.Kind == "object" && m.Index == 0);
        Assert.Equal("Metadata/MiscellaneousObjects/Waypoint", waypoint.Label);
        Assert.Equal("Waypoint", waypoint.Caption);
        Assert.Equal("pin", waypoint.Icon);
        Assert.Equal("warn", waypoint.Brush);
        Assert.True(waypoint.Framed);
        Assert.Equal("user", markers.Single(m => m.Kind == "object" && m.Index == 1).Icon);
        Assert.Equal("good", markers.Single(m => m.Kind == "object" && m.Index == 1).Brush);
        Assert.Equal("book", markers.Single(m => m.Kind == "object" && m.Index == 2).Icon);
        Assert.DoesNotContain(markers, m => m.Kind == "object" && (m.Index == 3 || m.Index == 6));
        Assert.Contains(markers, m => m.Kind == "object" && m.Index == 4);
        Assert.Contains(markers, m => m.Kind == "object" && m.Index == 5);
        Assert.Equal("Beach Boss", markers.Single(m => m.Kind == "point").Label);
        Assert.Equal("skull", markers.Single(m => m.Kind == "point").Icon);
        Assert.Equal("Entrance 2 (arrival only)", markers.Single(m => m.Kind == "entrance").Label);
        Assert.Equal("muted", markers.Single(m => m.Kind == "entrance").Brush);
        Assert.Contains("Area teleport 0", markers.Single(m => m.Kind == "exit" && m.Index == 1).Label);
        Assert.Equal("swap", markers.Single(m => m.Kind == "exit" && m.Index == 1).Icon);
        Assert.Equal("Rare pack anchor", markers.Single(m => m.Kind == "pack").Label);
        Assert.Equal("group", markers.Single(m => m.Kind == "pack").Icon);
        Assert.Equal("Shrine", markers.Single(m => m.Kind == "encounter").Label);
        Assert.True(markers.Single(m => m.Kind == "encounter").Framed);

        var defaultLayers = new WebMapLayers(MonsterPacks: true);
        var defaultMarkers = WebMapPresentation.CreateMarkers(map, defaultLayers);
        Assert.DoesNotContain(defaultMarkers, m => m.Kind == "object" && m.Index == 5);
        Assert.DoesNotContain(defaultMarkers, m => m.Kind == "exit" && m.Index == 2);
        Assert.Contains(defaultMarkers, m => m.Kind == "pack");
        Assert.DoesNotContain(defaultMarkers, m => m.Kind == "encounter");

        var objectDetails = WebMapPresentation.MarkerDetails(map, markers, "object", 0, true)!;
        Assert.Equal("Waypoint", objectDetails.Heading);
        Assert.Equal("Coordinates: 1, 2", objectDetails.Coordinates);
        Assert.Contains("Metadata/MiscellaneousObjects/Waypoint", objectDetails.Details);
        Assert.Equal("Metadata/MiscellaneousObjects/Waypoint", objectDetails.MarkerId);
        Assert.Null(objectDetails.DestinationId);

        var entranceDetails = WebMapPresentation.MarkerDetails(map, markers, "entrance", 0, true)!;
        Assert.Equal("Entrance 2", entranceDetails.Heading);
        Assert.Contains("Arena (MapWorlds10)", entranceDetails.Details);
        Assert.Contains("Arrival only", entranceDetails.Details);
        Assert.Equal("MapWorlds10", entranceDetails.DestinationId);

        var exitDetails = WebMapPresentation.MarkerDetails(map, markers, "exit", 0, true)!;
        Assert.Equal("Entrance and exit", exitDetails.Heading);
        Assert.Equal("MapWorlds10", exitDetails.DestinationId);
        var teleportDetails = WebMapPresentation.MarkerDetails(map, markers, "exit", 1, true)!;
        Assert.Contains("Target: 50, 60", teleportDetails.Details);
        Assert.Null(teleportDetails.DestinationId);

        var packDetails = WebMapPresentation.MarkerDetails(map, markers, "pack", 0, true)!;
        Assert.Equal("Rare pack anchor", packDetails.Heading);
        Assert.Contains("Room-authored anchor; actual monsters and positions may differ.", packDetails.Details);
        Assert.Contains("MapWorlds2-torch", packDetails.Details);

        var pointDetails = WebMapPresentation.MarkerDetails(map, markers, "point", 0, true)!;
        Assert.Equal("Beach Boss", pointDetails.Heading);
        Assert.Contains("mapboss", pointDetails.Details);
        Assert.Contains("b1", pointDetails.Details);
        Assert.Equal("b1", pointDetails.MarkerId);

        var encounterDetails = WebMapPresentation.MarkerDetails(map, markers, "encounter", 0, true)!;
        Assert.Equal("Shrine", encounterDetails.Heading);
        Assert.Contains("Placed encounter object; this is not live server state.", encounterDetails.Details);
        Assert.Equal("shrine", encounterDetails.MarkerId);

        Assert.Null(WebMapPresentation.MarkerDetails(map, markers, "exit", 99, true));
        Assert.Equal("MapWorlds10", WebMapPresentation.DestinationId(map, "entrance", 0));

        var tiles = WebMapPresentation.TileEntries(map, new WebMapLayers(), null);
        Assert.Single(tiles);
        Assert.Equal("Beach.tdt  (1)", tiles[0].Label);
        Assert.Equal("Tiles/Beach.tdt", tiles[0].Path);
        var allTiles = WebMapPresentation.TileEntries(map, new WebMapLayers(AllTiles: true), "blank");
        Assert.Single(allTiles);
        Assert.Equal("Tiles/Blank.tdt", allTiles[0].Path);
        Assert.Empty(WebMapPresentation.MarkerEntries(markers, "no such marker"));
        Assert.Single(WebMapPresentation.MarkerEntries(markers, "beach boss"));

        string details = WebMapPresentation.FormatDetails(map);
        Assert.Contains("Area: Beach (MapWorlds2)", details);
        Assert.Contains("Seed: 7", details);
        Assert.Contains("Requested seed: 5", details);
        Assert.Contains("Area level: 68", details);
        Assert.Contains("Layout: 4 × 3 tiles", details);
        Assert.Contains("Checkout revision: abc123", details);
        Assert.Contains("Tracked files modified", details);
        Assert.Contains("Warnings: doodad", details);
        Assert.Contains("Monster pack data unavailable or incomplete: MonsterPacks.json", details);
    }

    [Fact]
    public void Map_layers_default_and_round_trip_through_web_settings()
    {
        using var temp = new TempDirectory();
        var store = new WebSettingsStore(temp.Path);
        Assert.Equal(new WebMapLayers(), store.MapLayers);

        var saved = new WebMapLayers(false, true, false, true, true, true, true, true);
        store.SaveMapLayers(saved);
        Assert.Equal(saved, store.MapLayers);

        var reloaded = new WebSettingsStore(temp.Path);
        Assert.Equal(saved, reloaded.MapLayers);
        string json = File.ReadAllText(Path.Combine(temp.Path, "web-settings.json"));
        Assert.Contains("\"MapLayers\"", json);
        Assert.Contains("\"Grid\": true", json);
        Assert.Contains("\"Walkability\": false", json);
    }
}
