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

public sealed record WebLabResult(LabDay? Day, string? Error = null);

public sealed record WebCrafterStatus(bool Available, bool GatewayBuilt, bool WaypointToolsInstalled, bool WaypointToolsLoaded, string? Error = null);

public sealed record WebCrafterCatalogResult(CrafterCatalog? Catalog, DateTime BuiltUtc, string? Error = null);

public sealed record WebItemGiveResult(bool Ok, string Message);

public sealed record WebCraftedItemsResult(IReadOnlyList<CraftedItem> Items, string? Error = null);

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
