using System.Globalization;
using System.Text.Json;
using Launcher.Core;

namespace Waypoint.Web;

public sealed record WebCommandCatalog(IReadOnlyList<ChatCommand> Commands, DateTime BuiltUtc, string? Error = null);

public sealed record WebLabResult(LabDay? Day, string? Error = null);

public sealed record WebCrafterStatus(bool Available, bool GatewayBuilt, bool WaypointToolsInstalled, bool WaypointToolsLoaded, string? Error = null);

public sealed record WebCrafterCatalogResult(CrafterCatalog? Catalog, DateTime BuiltUtc, string? Error = null);

public sealed record WebItemGiveResult(bool Ok, string Message);

public sealed record WebCraftedItemsResult(IReadOnlyList<CraftedItem> Items, string? Error = null);

public enum WebCraftedStore { Item, Unique, Gem }

public sealed record WebServicePerformance(string Name, int ProcessId, bool Running, double CpuPercent, double MemoryMb,
    int Threads, TimeSpan Uptime, int[] Ports);
