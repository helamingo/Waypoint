using Waypoint;
namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class GatewayToolsTests
{
    [Fact]
    public void Gateway_commands_parse_json_lines_and_keep_argument_kinds()
    {
        const string output = """
            [gateway] loading module Game
            {"name":"waypoint_status","usage":"/waypoint_status (show the server status)","args":[]}
            {"name":"goto","usage":"/goto <area> (teleport to an area)","args":["area"]}
            not json
            {"name":"give","usage":"/item_give [item]"}
            """;
        var commands = GatewayCommandListing.Parse(output);
        // The shared parser keeps the Gateway's order (desktop completion relies on it); the web cache sorts by name.
        Assert.Equal(["waypoint_status", "goto", "give"], commands.Select(c => c.Name));
        Assert.Equal("/goto <area>", commands[1].Short);
        Assert.Equal("teleport to an area", commands[1].Explanation);
        Assert.Equal(["area"], commands[1].Args);
        Assert.Empty(commands[0].Args);
        Assert.Contains("goto", commands[1].SearchText);
        Assert.Contains("area", commands[1].SearchText);
    }

    [Fact]
    public void Lab_parser_numbers_rooms_sums_shortest_way_and_lists_features()
    {
        const string output = """
            [gateway] labyrinth day 123: loaded
            {"type":"day","seed":123,"date":"2026-12-27"}
            {"type":"tier","tier":1,"name":"The Labyrinth"}
            {"type":"room","tier":1,"index":0,"area":"a0","name":"Start","slot":0,"place":1,"x":1,"y":1,"links":[-1,1],"secrets":[{"id":"Hidden","name":"","number":1}],"izaro":0}
            {"type":"room","tier":1,"index":1,"area":"a1","name":"Hall","slot":0,"place":2,"x":2,"y":1,"links":[0,2],"secrets":[{"id":"Puzzle","name":"","number":2}],"izaro":0}
            {"type":"room","tier":1,"index":2,"area":"a2","name":"Passage","slot":1,"place":1,"x":1,"y":1,"links":[1,3],"secrets":[{"id":"Gauntlet","name":"","number":3}],"izaro":0}
            {"type":"room","tier":1,"index":3,"area":"a3","name":"Trial","slot":1,"place":2,"x":2,"y":1,"links":[2,-1],"secrets":[{"id":"GargoylesNormal1","name":"","number":4}],"izaro":1}
            {"type":"tier","tier":4,"name":"The Eternal Labyrinth"}
            {"type":"room","tier":4,"index":0,"area":"e0","name":"Domain","slot":0,"place":1,"x":0.5,"y":1,"links":[-1],"secrets":[],"izaro":0}
            """;
        var day = LabLayoutParser.Parse(output);
        Assert.Equal(123u, day.Seed);
        Assert.Equal(new DateOnly(2026, 12, 27), day.Date);
        Assert.Equal(2, day.Tiers.Count);
        Assert.Equal("The Labyrinth", day.Tiers[0].Name);
        Assert.Equal([1, 2, 3, 4], day.Tiers[0].Rooms.Select(r => r.Number));
        Assert.Equal([-1, 1], day.Tiers[0].Rooms[0].Links);
        Assert.Equal(3, day.Tiers[0].Links().Count);

        var way = day.Tiers[0].ShortestWay();
        Assert.Equal(4, way.Length);
        Assert.Equal([0, 1, 2, 3], way.Rooms.Order());
        Assert.Equal(3, way.Links.Count);

        Assert.Equal([1], day.Tiers[0].Holding(LabFeature.Darkshrine));
        Assert.Equal([2], day.Tiers[0].Holding(LabFeature.Puzzle));
        Assert.Equal([3], day.Tiers[0].Holding(LabFeature.TrapGauntlet));
        Assert.Empty(day.Tiers[0].Holding(LabFeature.GoldKey));
        var fights = day.Tiers[0].IzaroFights();
        Assert.Single(fights);
        Assert.Equal(1, fights[0].Fight);
        Assert.Equal(["Gargoyles"], fights[0].Mechanics);

        var eternal = day.Tiers[1];
        Assert.Single(eternal.Rooms);
        Assert.Equal(1, eternal.ShortestWay().Length);
        Assert.Equal([1], eternal.Rooms.Select(r => r.Number));
    }

    [Fact]
    public void Lab_doors_are_placed_on_circle_sides_like_desktop()
    {
        const string output = """
            {"type":"day","seed":1,"date":"2026-12-27"}
            {"type":"tier","tier":1,"name":"The Labyrinth"}
            {"type":"room","tier":1,"index":0,"area":"a0","name":"Start","slot":0,"place":1,"x":1,"y":1,"links":[-1,1],"secrets":[],"izaro":0}
            {"type":"room","tier":1,"index":1,"area":"a1","name":"Hall","slot":0,"place":2,"x":2,"y":1,"links":[0,2],"secrets":[],"izaro":0}
            {"type":"room","tier":1,"index":2,"area":"a2","name":"Passage","slot":1,"place":1,"x":1,"y":1,"links":[1,3],"secrets":[],"izaro":0}
            {"type":"room","tier":1,"index":3,"area":"a3","name":"Trial","slot":1,"place":2,"x":2,"y":1,"links":[2,-1],"secrets":[],"izaro":1}
            """;
        var tier = LabLayoutParser.Parse(output).Tiers.Single();
        var sides = tier.DoorSides();
        Assert.Equal([(-1, 270.0), (1, 30.0)], sides[0].OrderBy(s => s.Key).Select(s => (s.Key, s.Value)));
        Assert.Equal([(0, 270.0), (2, 30.0)], sides[1].OrderBy(s => s.Key).Select(s => (s.Key, s.Value)));
        Assert.Equal([(1, 270.0), (3, 30.0)], sides[2].OrderBy(s => s.Key).Select(s => (s.Key, s.Value)));
        Assert.Equal([(-1, 0.0), (2, 180.0)], sides[3].OrderBy(s => s.Key).Select(s => (s.Key, s.Value)));
    }

    [Fact]
    public void Lab_secret_ids_map_to_features_and_mechanics()
    {
        Assert.Equal(LabFeature.TrapGauntlet, LabFeatures.Of("Gauntlet"));
        Assert.Equal(LabFeature.EscortGauntlet, LabFeatures.Of("Payload"));
        Assert.Equal(LabFeature.Argus, LabFeatures.Of("Argus"));
        Assert.Equal(LabFeature.Darkshrine, LabFeatures.Of("Hidden"));
        Assert.Equal(LabFeature.GoldDoor, LabFeatures.Of("GoldDoorModal"));
        Assert.Equal(LabFeature.Reliquary, LabFeatures.Of("Trinket"));
        Assert.Null(LabFeatures.Of("GargoylesNormal1"));
        Assert.Equal("Gargoyles", LabFeatures.Mechanic("GargoylesNormal1"));
        Assert.Equal("Gargoyles", LabFeatures.Mechanic("GargoylesEndgame2"));
        Assert.Equal("Charge disruptors", LabFeatures.Mechanic("ChargeDisruptorsEndgame1"));
        Assert.Equal("CustomMechanic", LabFeatures.Mechanic("CustomMechanic2"));
    }
}
