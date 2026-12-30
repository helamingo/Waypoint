using System.Text;

namespace Waypoint.Web;

/// <summary>The address and port keys of a LocalExile folder's Config/localexile.conf that the web panel edits for remote
/// players. Missing keys mean the LocalExile defaults; unrelated lines, comments and formatting stay untouched.</summary>
public sealed record LocalExileNetworkConfig(
    string LoginBindAddress,
    int LoginPort,
    string GatewayBindAddress,
    int GatewayPort,
    string GatewayPublicAddress,
    int PatchPort);

public static class LocalExileConfig
{
    public const string LoginBindKey = "Login.BindAddress";
    public const string LoginPortKey = "Login.Port";
    public const string GatewayBindKey = "Gateway.BindAddress";
    public const string GatewayPortKey = "Gateway.Port";
    public const string GatewayPublicKey = "Gateway.PublicAddress";
    public const string PatchPortKey = "Patch.Port";

    public static string PathFor(string repoPath) => Path.Combine(repoPath, "Config", "localexile.conf");

    public static LocalExileNetworkConfig Read(string repoPath)
    {
        string text = "";
        try { if (File.Exists(PathFor(repoPath))) text = File.ReadAllText(PathFor(repoPath)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var values = Parse(text);
        string Text(string key, string fallback) => values.TryGetValue(key, out string? value) && value.Length > 0 ? value : fallback;
        int Number(string key, int fallback) => values.TryGetValue(key, out string? value) && int.TryParse(value, out int number) ? number : fallback;
        return new(Text(LoginBindKey, "127.0.0.1"), Number(LoginPortKey, 20493), Text(GatewayBindKey, "127.0.0.1"),
            Number(GatewayPortKey, 6112), Text(GatewayPublicKey, "127.0.0.1"), Number(PatchPortKey, 12995));
    }

    public static Dictionary<string, string> Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int at = line.IndexOf('=');
            if (at <= 0) continue;
            string key = line[..at].Trim(), value = line[(at + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
            values[key] = value;
        }
        return values;
    }

    /// <summary>Writes the given keys, replacing every existing line of a key and appending keys the file lacks.
    /// A missing file is created with a short comment header; other keys keep the LocalExile defaults.</summary>
    public static void Update(string repoPath, IReadOnlyDictionary<string, string> values)
    {
        foreach (var (key, value) in values)
        {
            if (key.Length == 0 || key.Any(c => c is '\r' or '\n' or '=' || char.IsControl(c)))
                throw new ArgumentException("Invalid configuration key.");
            if (value.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
                throw new ArgumentException($"Invalid value for {key}.");
        }
        string path = PathFor(repoPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string text = File.Exists(path) ? File.ReadAllText(path) : "";
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Length == 0 ? new List<string>() : text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int at = line.IndexOf('=');
            if (at <= 0) continue;
            string key = line[..at].Trim();
            if (!values.ContainsKey(key)) continue;
            lines[i] = $"{key} = {values.First(v => v.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value}";
            written.Add(key);
        }
        if (lines.Count == 0 && written.Count == 0)
        {
            lines.Add("# LocalExile server configuration (written by Waypoint Web; a missing key keeps its LocalExile default)");
            lines.Add("# Key = Value, one per line. See LocalExile's Agents/GettingStarted.md for all keys.");
            lines.Add("");
        }
        foreach (var (key, value) in values)
            if (!written.Contains(key)) lines.Add($"{key} = {value}");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, string.Join(newline, lines) + newline, new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }

    /// <summary>IPv4 or a DNS-style hostname (letters, digits, dots, hyphens) usable before :port in a gateway list.</summary>
    public static bool IsValidHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        value = value.Trim();
        if (value.Length is < 1 or > 253 || value.Contains(':')) return false;
        if (System.Net.IPAddress.TryParse(value, out var address))
            return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
        string[] labels = value.Split('.');
        if (labels.Any(label => label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-'
            || label.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))))
            return false;
        return true;
    }

    public static bool IsIp(string value) =>
        System.Net.IPAddress.TryParse(value, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

    /// <summary>LocalExile parses Gateway.PublicAddress with IPAddress.Parse when sending a character into the game, so
    /// that value must be an IPv4 address rather than a hostname.</summary>
    public static bool IsValidGatewayAddress(string? value) =>
        !string.IsNullOrWhiteSpace(value) && IsIp(value.Trim());

    public static bool IsValidPort(int port) => port is >= 1 and <= 65535;

    /// <summary>The UTF-16LE gateway list, with a BOM and CRLF, as the client reads it. Both entries point at the one login server.</summary>
    public static byte[] GatewayListBytes(string host, int loginPort)
    {
        string text = $"Europe;Local (EU);{host}:{loginPort};{host};false\r\nAmerica;Local (US);{host}:{loginPort};{host};false\r\n";
        return [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)];
    }
}
