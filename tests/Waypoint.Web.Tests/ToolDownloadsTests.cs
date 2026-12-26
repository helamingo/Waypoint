using System.Text;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class ToolDownloadsTests
{
    [Fact]
    public void Checksum_lookup_handles_binary_marker_and_utf16_releases()
    {
        const string name = "powershell-7.7.1-linux-x64.tar.gz";
        string hash = new('a', 64);
        byte[] utf16 = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes($"{hash} *{name}\r\n")];
        string text = ToolDownloads.DecodeText(utf16);
        Assert.Equal(hash, ToolDownloads.FindSha256(text, name));
        Assert.Null(ToolDownloads.FindSha256(text, "node-v24.24.0-linux-x64.tar.gz"));
        Assert.Equal(new string('b', 64), ToolDownloads.FindSha256($"{new string('b', 64)}  other.zip\r\n", "other.zip"));
        Assert.Null(ToolDownloads.FindSha256($"prefix {new string('b', 64)}  other.zip\r\n", "other.zip"));
        Assert.Null(ToolDownloads.FindSha256("not a checksum file", name));
    }

    [Fact]
    public void Powershell_release_json_finds_linux_x64_archive_and_hash_asset()
    {
        const string json = """
        {
          "tag_name": "v7.7.1",
          "assets": [
            { "name": "powershell-7.7.1-linux-x64-fxdependent.tar.gz", "browser_download_url": "https://github.com/PowerShell/PowerShell/releases/download/v7.7.1/fx.tar.gz" },
            { "name": "powershell-7.7.1-linux-x64.tar.gz", "browser_download_url": "https://github.com/PowerShell/PowerShell/releases/download/v7.7.1/powershell-7.7.1-linux-x64.tar.gz" },
            { "name": "hashes.sha256", "browser_download_url": "https://github.com/PowerShell/PowerShell/releases/download/v7.7.1/hashes.sha256" }
          ]
        }
        """;
        var (release, error) = ToolDownloads.PowerShellAsset(json);
        Assert.Null(error);
        Assert.NotNull(release);
        Assert.Equal("powershell-7.7.1-linux-x64.tar.gz", release.FileName);
        Assert.Equal("7.7.1", release.Version);
        Assert.Equal("https://github.com/PowerShell/PowerShell/releases/download/v7.7.1/powershell-7.7.1-linux-x64.tar.gz", release.AssetUrl);
        Assert.Equal("https://github.com/PowerShell/PowerShell/releases/download/v7.7.1/hashes.sha256", release.HashUrl);
        var (missing, missingError) = ToolDownloads.PowerShellAsset("""{"tag_name":"v7.7.1","assets":[]}""");
        Assert.Null(missing);
        Assert.Contains("no powershell-7.7.1-linux-x64.tar.gz", missingError);
    }

    [Fact]
    public void Node_release_index_picks_the_linux_x64_tarball_with_its_hash()
    {
        string hash = new('c', 64);
        var download = ToolDownloads.NodeLinuxX64($"{new string('d', 64)}  node-v24.24.0-darwin-arm64.tar.gz\r\n{hash}  node-v24.24.0-linux-x64.tar.gz\r\n");
        Assert.NotNull(download);
        Assert.Equal("node-v24.24.0-linux-x64.tar.gz", download.FileName);
        Assert.Equal("24.24.0", download.Version);
        Assert.Equal(hash, download.Sha256);
        Assert.Equal("https://nodejs.org/dist/latest-v24.x/node-v24.24.0-linux-x64.tar.gz", download.Url);
        Assert.Null(ToolDownloads.NodeLinuxX64("nothing useful"));
    }
}
