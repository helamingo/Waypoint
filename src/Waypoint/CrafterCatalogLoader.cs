namespace Waypoint;

/// <summary>Desktop loading of the Gateway's item crafter catalog. The catalog model and parser are shared with
/// Waypoint Web in Launcher.Core; only the checkout's Gateway lookup and process call live here.</summary>
static class CrafterCatalogLoader
{
    static CrafterCatalog? _loaded;

    /// <summary>The catalog of the Gateway the servers run, read again after it was built again.</summary>
    public static async Task<CrafterCatalog> LoadAsync()
    {
        string dll = Repo.ServerDll("Gateway");
        if (!File.Exists(dll)) throw new FileNotFoundException(L.Text("{0} is not built yet: start the servers once (live.ps1 builds it)", dll));
        DateTime built = File.GetLastWriteTimeUtc(dll);
        if (_loaded is { } loaded && loaded.Built == built) return loaded;
        // A Gateway built before the crafter hook does not know `crafter` and starts for real: the saves, Auth, the port.
        // Its assembly says whether it has the hook (the ItemCrafter type), read without running it. /item_give, which
        // came with the hook, moved to the gm-commands mod in v0.4.0-beta, so `commands` no longer lists it everywhere.
        if (!CrafterCatalog.HasCrafter(CrafterCatalog.GatewayAssembly(dll))) throw new InvalidOperationException(NoCrafter);
        string output = await CommandCatalog.AskGateway(TimeSpan.FromSeconds(90), dll, "crafter");
        var catalog = CrafterCatalog.Parse(output);
        if (catalog.Bases.Count == 0) throw new InvalidOperationException(NoCrafter);
        catalog.Built = built;
        return _loaded = catalog;
    }

    static string NoCrafter => L.Text("This checkout's Gateway has no item crafter yet: update LocalExile, then play or start the servers once to build it.");
}
