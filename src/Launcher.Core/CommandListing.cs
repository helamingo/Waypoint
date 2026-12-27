using System.Text.Json;

namespace Waypoint;

/// <param name="Args">What the leading arguments name (area, monster, item …), for their suggestions.</param>
public sealed record ChatCommand(string Name, string Usage, IReadOnlyList<string> Args)
{
    public ChatCommand(string name, string usage) : this(name, usage, []) { }

    /// <summary>The usage without its " (explanation)", as /commands lists it.</summary>
    public string Short => Usage.IndexOf(" (", StringComparison.Ordinal) is int i and >= 0 ? Usage[..i] : Usage;
    public string Explanation => Usage.IndexOf(" (", StringComparison.Ordinal) is int i and >= 0 ? Usage[(i + 2)..].TrimEnd(')') : "";
    /// <summary>Everything a search box may match for this command.</summary>
    public string SearchText => $"{Name} {Usage} {string.Join(' ', Args)}";
}

/// <summary>Parses the Gateway's <c>commands</c> listing mode: one {"name", "usage", "args"} JSON object per line
/// ("args" may be missing); other lines are the Gateway's own log and are skipped.</summary>
public static class GatewayCommandListing
{
    public static IReadOnlyList<ChatCommand> Parse(string jsonLines)
    {
        var commands = new List<ChatCommand>();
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
            commands.Add(new ChatCommand(name.Trim(), usage, args));
        }
        return commands;
    }
}
