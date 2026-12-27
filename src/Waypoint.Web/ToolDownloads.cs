using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Launcher.Core;

namespace Waypoint.Web;

public sealed record ToolDownload(string FileName, string Version, string Sha256, string Url);
public sealed record PowerShellRelease(string FileName, string Version, string AssetUrl, string HashUrl);

/// <summary>Parsers for the checksum and release metadata used by the panel's own Linux tool downloads
/// (official PowerShell and Node.js releases). Pure and tested so a wrong or missing checksum always stops an install.</summary>
public static class ToolDownloads
{
    public const string PowerShellLatest = "https://api.github.com/repos/PowerShell/PowerShell/releases/latest";
    public const string NodeLatestSums = "https://nodejs.org/dist/latest-v24.x/SHASUMS256.txt";
    public const string NodeLatestBase = "https://nodejs.org/dist/latest-v24.x/";

    public static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Finds the SHA-256 line for <paramref name="fileName"/> in a sha256sums-style file ("hash  name" or "hash *name").</summary>
    public static string? FindSha256(string checksumText, string fileName)
    {
        foreach (string raw in checksumText.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            string[] parts = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            string name = parts[^1].TrimStart('*');
            if (!name.Equals(fileName, StringComparison.Ordinal)) continue;
            if (parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit)) return parts[0].ToLowerInvariant();
        }
        return null;
    }

    /// <summary>Parses GitHub's latest-release JSON for the official PowerShell linux-x64 tar.gz and its hashes.sha256 asset.</summary>
    public static (PowerShellRelease? Release, string? Error) PowerShellAsset(string releaseJson)
    {
        try
        {
            using var document = JsonDocument.Parse(releaseJson);
            var root = document.RootElement;
            string tag = root.TryGetProperty("tag_name", out var tagValue) ? tagValue.GetString() ?? "" : "";
            if (ReleaseVersion.Parse(tag) is null) return (null, L.Text("The PowerShell release has no usable version tag."));
            string version = tag.TrimStart('v', 'V');
            string fileName = $"powershell-{version}-linux-x64.tar.gz";
            string? assetUrl = null, hashUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    string? url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (url is null) continue;
                    if (name.Equals(fileName, StringComparison.OrdinalIgnoreCase)) assetUrl = url;
                    else if (name.Equals("hashes.sha256", StringComparison.OrdinalIgnoreCase)) hashUrl = url;
                }
            if (assetUrl is null) return (null, L.Text("PowerShell release {0} has no {1}.", tag, fileName));
            if (hashUrl is null) return (null, L.Text("PowerShell release {0} has no hashes.sha256.", tag));
            return (new PowerShellRelease(fileName, version, assetUrl, hashUrl), null);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return (null, L.Text("Could not read the PowerShell release: {0}", e.Message));
        }
    }

    public static ToolDownload? NodeLinuxX64(string sumsText)
    {
        var match = Regex.Match(sumsText.Replace("\r\n", "\n"), @"(?m)^([0-9a-fA-F]{64})\s+\*?(node-v(\d+\.\d+\.\d+)-linux-x64\.tar\.gz)\s*$");
        return match.Success ? new(match.Groups[2].Value, match.Groups[3].Value, match.Groups[1].Value.ToLowerInvariant(), NodeLatestBase + match.Groups[2].Value) : null;
    }
}
