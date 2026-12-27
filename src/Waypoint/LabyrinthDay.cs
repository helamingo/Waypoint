using System.Globalization;

namespace Waypoint;

/// <summary>
/// The day's Labyrinths from the Gateway itself (<c>GameServer.Gateway labyrinth [yyyy-mm-dd]</c>, the server's
/// <c>LabyrinthDay.Listing</c>): the layout the client builds from the day's seed, each room's area as the official server
/// picks it, its map position, connections and secrets. The layout types, parser and door geometry are shared with
/// Waypoint Web in Launcher.Core; this class adds the desktop checkout's loading and caching.
/// </summary>
sealed class LabyrinthDay
{
    public uint Seed { get; }
    /// <summary>The UTC day, or null when the server's seed is fixed (<c>Game_LAB_SEED</c>).</summary>
    public DateOnly? Date { get; }
    public IReadOnlyList<LabTier> Tiers { get; }

    LabyrinthDay(uint seed, DateOnly? date, IReadOnlyList<LabTier> tiers) { Seed = seed; Date = date; Tiers = tiers; }

    static readonly Dictionary<(DateTime Built, DateOnly Day), LabyrinthDay> Loaded = [];

    /// <summary>The UTC day the Labyrinth is on now; a new layout comes at UTC midnight.</summary>
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    /// <summary>A day's Labyrinths from the Gateway this checkout built, asked once per build and day.</summary>
    public static async Task<LabyrinthDay> LoadAsync(DateOnly day)
    {
        string dll = Repo.ServerDll("Gateway");
        if (!File.Exists(dll)) throw new FileNotFoundException(L.Text("{0} is not built yet: start the servers once (live.ps1 builds it)", dll));
        DateTime built = File.GetLastWriteTimeUtc(dll);
        lock (Loaded) if (Loaded.TryGetValue((built, day), out var known)) return known;
        // A Gateway built before the hook does not know `labyrinth` and would start for real: the saves, Auth, the port.
        // Its assembly says whether it has the hook (LabyrinthDay.Listing), read without running it; /lab_layout moved
        // to the gm-commands mod, so `commands` no longer lists it everywhere.
        if (!HasLabyrinth(CrafterCatalog.GatewayAssembly(dll)) && !HasLayouts(await CommandCatalog.LoadAsync()))
            throw new InvalidOperationException(NoLayouts);
        var loaded = Parse(await CommandCatalog.AskGateway(TimeSpan.FromSeconds(60), dll, "labyrinth", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        if (loaded.Tiers.Count == 0) throw new InvalidOperationException(NoLayouts);
        lock (Loaded) Loaded[(built, day)] = loaded;
        return loaded;
    }

    static string NoLayouts => L.Text("This checkout's Gateway cannot list the Labyrinth's layouts yet: update LocalExile, then play or start the servers once to build it.");

    /// <summary>Whether this Gateway build has the `labyrinth` mode: its assembly defines <c>LabyrinthDay.Listing</c>.</summary>
    internal static bool HasLabyrinth(string assembly) => GatewayMetadata.HasTypeMethod(assembly, "LabyrinthDay", "Listing");

    /// <summary>Whether this Gateway build has the `labyrinth` mode: its /lab_layout takes a date.</summary>
    internal static bool HasLayouts(CommandCatalog commands) => LabLayoutParser.HasDateLayouts(commands.All);

    /// <summary>The `labyrinth` mode's JSON lines; other lines (the Gateway's own log) are skipped.</summary>
    internal static LabyrinthDay Parse(string jsonLines)
    {
        var day = LabLayoutParser.Parse(jsonLines);
        return new LabyrinthDay(day.Seed, day.Date, day.Tiers);
    }
}
