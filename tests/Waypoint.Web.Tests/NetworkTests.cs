using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class NetworkTests
{
    [Fact]
    public void Config_update_preserves_comments_and_other_keys()
    {
        using var repo = new TempDirectory();
        string path = LocalExileConfig.PathFor(repo.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "# my comment\nPatch.Port = 12995\nLogin.Port = 20493\nUnrelated.Key = keep me\n");
        var defaults = LocalExileConfig.Read(repo.Path);
        Assert.Equal("127.0.0.1", defaults.LoginBindAddress);
        Assert.Equal(20493, defaults.LoginPort);
        Assert.Equal(6112, defaults.GatewayPort);
        LocalExileConfig.Update(repo.Path, new Dictionary<string, string>
        {
            ["Login.BindAddress"] = "0.0.0.0",
            ["Login.Port"] = "21493",
            ["Gateway.BindAddress"] = "0.0.0.0",
            ["Gateway.Port"] = "16112",
            ["Gateway.PublicAddress"] = "play.example.lan",
            ["Patch.Port"] = "13995",
        });
        string text = File.ReadAllText(path);
        Assert.Contains("# my comment", text);
        Assert.Contains("Unrelated.Key = keep me", text);
        var updated = LocalExileConfig.Read(repo.Path);
        Assert.Equal("0.0.0.0", updated.LoginBindAddress);
        Assert.Equal("0.0.0.0", updated.GatewayBindAddress);
        Assert.Equal(21493, updated.LoginPort);
        Assert.Equal(16112, updated.GatewayPort);
        Assert.Equal(13995, updated.PatchPort);
        Assert.Equal("play.example.lan", updated.GatewayPublicAddress);
        Assert.Equal(1, text.Split('\n').Count(l => l.TrimStart().StartsWith("Login.Port", StringComparison.Ordinal)));

        // A missing file is created with just the managed keys and a header; defaults still read for the rest.
        using var fresh = new TempDirectory();
        LocalExileConfig.Update(fresh.Path, new Dictionary<string, string> { ["Login.Port"] = "22000" });
        string created = File.ReadAllText(LocalExileConfig.PathFor(fresh.Path));
        Assert.Contains("# LocalExile server configuration", created);
        Assert.Equal(22000, LocalExileConfig.Read(fresh.Path).LoginPort);
        Assert.Equal(6112, LocalExileConfig.Read(fresh.Path).GatewayPort);
    }

    [Fact]
    public void Gateway_list_is_utf16le_with_bom_and_crlf()
    {
        byte[] bytes = LocalExileConfig.GatewayListBytes("play.local", 21493);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xFE, bytes[1]);
        string text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        Assert.Equal("Europe;Local (EU);play.local:21493;play.local;false\r\nAmerica;Local (US);play.local:21493;play.local;false\r\n", text);
    }

    [Fact]
    public void Host_and_port_validation_reject_unsafe_values()
    {
        Assert.True(LocalExileConfig.IsValidHost("192.168.1.50"));
        Assert.True(LocalExileConfig.IsValidHost("localexile.lan"));
        Assert.True(LocalExileConfig.IsValidHost("play-1.example.com"));
        Assert.False(LocalExileConfig.IsValidHost("bad host"));
        Assert.False(LocalExileConfig.IsValidHost("host:20493"));
        Assert.False(LocalExileConfig.IsValidHost("-bad.example"));
        Assert.False(LocalExileConfig.IsValidHost("host/evil"));
        Assert.False(LocalExileConfig.IsValidHost("::1"));
        Assert.True(LocalExileConfig.IsValidGatewayAddress("10.223.140.16"));
        Assert.False(LocalExileConfig.IsValidGatewayAddress("localexile.zt"));
        Assert.False(LocalExileConfig.IsValidGatewayAddress("10.0.0.1:6112"));
        Assert.False(LocalExileConfig.IsValidGatewayAddress("::1"));
        Assert.False(LocalExileConfig.IsValidGatewayAddress(""));
        Assert.True(LocalExileConfig.IsValidPort(1));
        Assert.True(LocalExileConfig.IsValidPort(65535));
        Assert.False(LocalExileConfig.IsValidPort(0));
        Assert.False(LocalExileConfig.IsValidPort(70000));
    }

    [Fact]
    public async Task Patch_relay_forwards_bytes_and_stops()
    {
        var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            using var accepted = await target.AcceptTcpClientAsync();
            await using var stream = accepted.GetStream();
            byte[] buffer = new byte[64];
            int read = await stream.ReadAsync(buffer);
            byte[] reply = Encoding.UTF8.GetBytes("welcome:" + Encoding.UTF8.GetString(buffer, 0, read));
            await stream.WriteAsync(reply);
        });
        int relayPort = FreePort();
        using var relay = new PatchRelay();
        relay.Apply(true, relayPort, targetPort);
        Assert.True(relay.Running);
        Assert.Null(relay.Error);
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, relayPort);
            await using var stream = client.GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes("hello"));
            byte[] buffer = new byte[64];
            int read = await stream.ReadAsync(buffer);
            Assert.Equal("welcome:hello", Encoding.UTF8.GetString(buffer, 0, read));
        }
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        target.Stop();
        relay.Apply(false, relayPort, targetPort);
        Assert.False(relay.Running);
        using var refused = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(async () => await refused.ConnectAsync(IPAddress.Loopback, relayPort).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Player_pack_contains_patched_exe_gateway_list_and_readme()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        MakeCheckoutClient(repo.Path, steam: false);
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(options, new AuditLog(data.Path));
            int relayPort = FreePort();
            var saved = await runtime.SaveNetworkAsync(new NetworkRequest(true, "play.local", "192.168.1.50", 21493, 16112, 13995, relayPort), "admin");
            Assert.NotNull(saved);
            Assert.True(saved.Ok, saved.Message);
            Assert.True((await runtime.NetworkStateAsync()).RelayRunning);
            var state = await runtime.NetworkStateAsync();
            Assert.Equal("Standalone", state.ClientLayout);
            Assert.Null(state.PackProblem);
            Assert.Equal("play.local", state.PlayerHost);

            var pack = await runtime.BuildPlayerPackAsync("admin");
            Assert.True(pack.Ok, pack.Message);
            Assert.NotNull(pack.FilePath);
            try
            {
                using var zip = ZipFile.OpenRead(pack.FilePath!);
                using (var exe = zip.GetEntry("Game.patched.exe")!.Open())
                using (var memory = new MemoryStream())
                {
                    exe.CopyTo(memory);
                    Assert.Equal("PATCHED-EXE-BYTES", Encoding.ASCII.GetString(memory.ToArray()));
                }
                Assert.Null(zip.GetEntry("Bundles2/gateway_list.txt"));
                using (var gateway = zip.GetEntry("gateway_list.txt")!.Open())
                using (var memory = new MemoryStream())
                {
                    gateway.CopyTo(memory);
                    Assert.Equal(LocalExileConfig.GatewayListBytes("play.local", 21493), memory.ToArray());
                }
                using var reader = new StreamReader(zip.GetEntry("README.txt")!.Open());
                string readme = reader.ReadToEnd();
                Assert.Contains("--patching-server play.local:" + relayPort, readme);
                Assert.Contains("Standalone layout", readme);
                Assert.Contains("GameServer.Patch gateway", readme);
                Assert.Contains("<server-ip>    play.local", readme);
                Assert.Contains("192.168.1.50", readme);
            }
            finally { File.Delete(pack.FilePath!); }
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Steam_player_pack_has_bundles_gateway_list_and_no_hosts_for_ip()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        MakeCheckoutClient(repo.Path, steam: true);
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(options, new AuditLog(data.Path));
            int relayPort = FreePort();
            var saved = await runtime.SaveNetworkAsync(new NetworkRequest(true, "10.0.0.5", "10.0.0.5", 21493, 16112, 13995, relayPort), "admin");
            Assert.True(saved!.Ok, saved.Message);
            var pack = await runtime.BuildPlayerPackAsync("admin");
            Assert.True(pack.Ok, pack.Message);
            try
            {
                using var zip = ZipFile.OpenRead(pack.FilePath!);
                Assert.NotNull(zip.GetEntry("Bundles2/gateway_list.txt"));
                using var reader = new StreamReader(zip.GetEntry("README.txt")!.Open());
                string readme = reader.ReadToEnd();
                Assert.Contains("Steam layout", readme);
                Assert.Contains("no hosts file entry is needed", readme);
                Assert.DoesNotContain("GameServer.Patch gateway", readme);
            }
            finally { File.Delete(pack.FilePath!); }
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Save_network_requires_ipv4_gateway_public_address()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        using var runtime = new WebRuntime(options, new AuditLog(data.Path));
        int relayPort = FreePort();
        var rejected = await runtime.SaveNetworkAsync(
            new NetworkRequest(true, "localexile.zt", "localexile.zt", 21493, 16112, 13995, relayPort), "admin");
        Assert.NotNull(rejected);
        Assert.False(rejected!.Ok);
        Assert.Contains("IPv4", rejected.Message);
        Assert.Equal("127.0.0.1", LocalExileConfig.Read(repo.Path).GatewayPublicAddress);
        Assert.False((await runtime.NetworkStateAsync()).RelayRunning);

        var saved = await runtime.SaveNetworkAsync(
            new NetworkRequest(true, "localexile.zt", "10.223.140.16", 21493, 16112, 13995, relayPort), "admin");
        Assert.NotNull(saved);
        Assert.True(saved!.Ok, saved.Message);
        Assert.Equal("10.223.140.16", LocalExileConfig.Read(repo.Path).GatewayPublicAddress);
        var state = await runtime.NetworkStateAsync();
        Assert.Equal("localexile.zt", state.PlayerHost);
        Assert.Equal("10.223.140.16", state.GatewayHost);
        Assert.True(state.RelayRunning);
    }

    [Fact]
    public async Task Full_client_pack_adds_lece_and_enabled_client_mods_only()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        MakeCheckoutClient(repo.Path, steam: true);

        string lece = Path.Combine(data.Path, "data", "lece-cache");
        Directory.CreateDirectory(Path.Combine(lece, "nativemods-host", "addresses"));
        File.WriteAllText(Path.Combine(lece, "LocalExile.ClientHost.dll"), "SHIM");
        File.WriteAllText(Path.Combine(lece, "version.dll"), "PROXY");
        File.WriteAllText(Path.Combine(lece, "nativemods-host", "LocalExile.Client.Host.dll"), "HOST");
        File.WriteAllText(Path.Combine(lece, "nativemods-host", "addresses", "3.29.3d.json"), "{}");
        File.WriteAllText(Path.Combine(data.Path, "data", "lece-cache.version"), "1.9.0");
        File.WriteAllText(Path.Combine(data.Path, "data", "lece-cache.checked"), DateTime.UtcNow.ToString("O"));

        string binaries = Path.Combine(repo.Path, "Mods", "Binaries");
        string addon = Directory.CreateDirectory(Path.Combine(binaries, "addon")).FullName;
        Directory.CreateDirectory(Path.Combine(addon, "client", "Metadata", "UI", "Mods", "addon"));
        File.WriteAllText(Path.Combine(addon, "mod.json"), """
            {"id":"addon","name":"Addon Mod","version":"1.2.3","enabled":false,"assembly":"addon.dll",
             "compatibleClientVersions":["1.0.0"],
             "nativeClient":{"required":false,"sdkVersionRange":">=1.0.0 <2.0.0","supportedBuilds":["3.29.3d"],"assembly":"addon.Client.dll"}}
            """);
        File.WriteAllText(Path.Combine(addon, "addon.dll"), "SERVER-ASSEMBLY");
        File.WriteAllText(Path.Combine(addon, "addon.Client.dll"), "CLIENT-ASSEMBLY");
        File.WriteAllBytes(Path.Combine(addon, "client", "Metadata", "UI", "Mods", "addon", "Badge.dds"), [1, 2, 3, 4]);

        string serverOnly = Directory.CreateDirectory(Path.Combine(binaries, "serveronly")).FullName;
        File.WriteAllText(Path.Combine(serverOnly, "mod.json"), """{"id":"serveronly","version":"1.0.0","assembly":"serveronly.dll"}""");
        File.WriteAllText(Path.Combine(serverOnly, "serveronly.dll"), "SERVER-ONLY");

        string disabled = Directory.CreateDirectory(Path.Combine(binaries, "disabledmod")).FullName;
        File.WriteAllText(Path.Combine(disabled, "mod.json"), """
            {"id":"disabledmod","version":"1.0.0","nativeClient":{"required":false,"assembly":"disabledmod.Client.dll"}}
            """);
        File.WriteAllText(Path.Combine(disabled, "disabledmod.Client.dll"), "DISABLED-CLIENT");
        File.WriteAllText(Path.Combine(binaries, "mod-state.txt"), "addon on\ndisabledmod off\n");

        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(options, new AuditLog(data.Path));
            int relayPort = FreePort();
            var saved = await runtime.SaveNetworkAsync(new NetworkRequest(true, "10.0.0.5", "10.0.0.5", 21493, 16112, 13995, relayPort), "admin");
            Assert.True(saved!.Ok, saved.Message);
            var pack = await runtime.BuildFullClientPackAsync("admin");
            Assert.True(pack.Ok, pack.Message);
            Assert.Equal("localexile-client-pack-steam.zip", pack.FileName);
            Assert.NotNull(pack.FilePath);
            try
            {
                using var zip = ZipFile.OpenRead(pack.FilePath!);
                Assert.NotNull(zip.GetEntry("Game.patched.exe"));
                Assert.NotNull(zip.GetEntry("gateway_list.txt"));
                Assert.NotNull(zip.GetEntry("Bundles2/gateway_list.txt"));
                Assert.NotNull(zip.GetEntry("lece/LocalExile.ClientHost.dll"));
                Assert.NotNull(zip.GetEntry("lece/version.dll"));
                Assert.NotNull(zip.GetEntry("lece/nativemods-host/LocalExile.Client.Host.dll"));
                Assert.NotNull(zip.GetEntry("lece/nativemods-host/addresses/3.29.3d.json"));
                Assert.Null(zip.GetEntry("lece/version.txt"));
                Assert.Null(zip.GetEntry("lece/checked.txt"));
                Assert.NotNull(zip.GetEntry("client-mods/addon/mod.json"));
                Assert.NotNull(zip.GetEntry("client-mods/addon/addon.Client.dll"));
                Assert.NotNull(zip.GetEntry("client-mods/addon/files/metadata/ui/mods/addon/badge.dds"));
                Assert.Null(zip.GetEntry("client-mods/addon/client/metadata/ui/mods/addon/badge.dds"));
                Assert.Null(zip.GetEntry("client-mods/addon/addon.dll"));
                Assert.Null(zip.GetEntry("client-mods/serveronly/mod.json"));
                Assert.Null(zip.GetEntry("client-mods/disabledmod/mod.json"));

                using (var manifest = new StreamReader(zip.GetEntry("client-mods/addon/mod.json")!.Open()))
                    Assert.Contains("\"enabled\": true", manifest.ReadToEnd());
                using (var script = new StreamReader(zip.GetEntry("Install-ClientAddons.ps1")!.Open()))
                {
                    string ps = script.ReadToEnd();
                    Assert.Contains(@"Bundles2\_.index.bin", ps);
                    Assert.Contains("$packMods", ps);
                    Assert.Contains("client-mods", ps);
                    Assert.Contains("$inPlace", ps);
                    Assert.Contains("Finishing the in-place installation", ps);
                }
                using (var launcher = new StreamReader(zip.GetEntry("Install-ClientAddons.cmd")!.Open()))
                    Assert.Contains("Install-ClientAddons.ps1", launcher.ReadToEnd());
                using (var play = new StreamReader(zip.GetEntry("Play-LocalExile.cmd")!.Open()))
                {
                    string cmd = play.ReadToEnd();
                    Assert.Contains("LECE_HOST_DIR", cmd);
                    Assert.Contains("NATIVEMODS_HOST_DIR", cmd);
                    Assert.Contains("--patching-server 10.0.0.5:" + relayPort, cmd);
                }
                using (var readme = new StreamReader(zip.GetEntry("README.txt")!.Open()))
                {
                    string text = readme.ReadToEnd();
                    Assert.Contains("Addon Mod (addon 1.2.3)", text);
                    Assert.Contains("--patching-server 10.0.0.5:" + relayPort, text);
                    Assert.DoesNotContain("disabledmod", text);
                    Assert.DoesNotContain("serveronly", text);
                }
            }
            finally { File.Delete(pack.FilePath!); }
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    static void MakeCheckoutClient(string repo, bool steam)
    {
        Directory.CreateDirectory(Path.Combine(repo, "scripts", "dev"));
        Directory.CreateDirectory(Path.Combine(repo, "Client"));
        File.WriteAllText(Path.Combine(repo, "GameServer.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(repo, "scripts", "dev", "live.ps1"), "# test");
        if (steam)
        {
            Directory.CreateDirectory(Path.Combine(repo, "Client", "Bundles2"));
            File.WriteAllBytes(Path.Combine(repo, "Client", "Bundles2", "_.index.bin"), [1, 2, 3]);
        }
        else
        {
            File.WriteAllText(Path.Combine(repo, "Client", "Content.ggpk"), "ggpk");
        }
        File.WriteAllText(Path.Combine(repo, "Client", "Game.patched.exe"), "PATCHED-EXE-BYTES");
    }

    static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
