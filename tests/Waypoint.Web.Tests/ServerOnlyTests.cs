using System.IO.Compression;
using System.Text.Json;
using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class ServerOnlyTests
{
    [Fact]
    public async Task Import_and_enable_server_only_mode_without_client()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        using var sources = new TempDirectory();
        MakeRelease(repo.Path);
        string zip = Path.Combine(sources.Path, "game-files.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("Data/WorldAreas.datc64").Open()))
            writer.Write("not a real table");
        string keys = Path.Combine(sources.Path, "login-keys.json");
        var keyJson = new Dictionary<string, string>();
        foreach (string name in new[] { "dsaP", "dsaQ", "dsaG", "dsaY", "dsaX", "serverStaticPrivate", "clientStaticPublic" })
            keyJson[name] = new string('1', 128);
        File.WriteAllText(keys, JsonSerializer.Serialize(keyJson));
        string badKeys = Path.Combine(sources.Path, "bad-keys.json");
        File.WriteAllText(badKeys, "{}");
        string badZip = Path.Combine(sources.Path, "bad.zip");
        File.WriteAllText(badZip, "not a zip");

        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(options, new AuditLog(data.Path));
            Assert.True(runtime.IsRelease);
            Assert.False(runtime.IsServerOnly);
            var status = (await runtime.StatusAsync()).ServerOnly;
            Assert.False(status.Enabled);
            Assert.False(status.Ready);
            Assert.Contains("data/game-files.zip", status.Missing);
            Assert.Contains("data/server-only/Game.patched.steam.exe", status.Missing);

            var bad = await runtime.ImportServerOnlyAsync(new ServerOnlyImportRequest(GameFilesZipPath: badZip), "admin");
            Assert.NotNull(bad);
            Assert.False(bad.Ok);
            Assert.Contains("valid game-files.zip", bad.Message);
            Assert.False(File.Exists(Path.Combine(repo.Path, "data", "game-files.zip")));

            var badKey = await runtime.ImportServerOnlyAsync(new ServerOnlyImportRequest(LoginKeysPath: badKeys), "admin");
            Assert.False(badKey!.Ok);
            Assert.Contains("not a LocalExile login key", badKey.Message);
            Assert.False(File.Exists(Path.Combine(repo.Path, "data", "login-keys.json")));

            var partial = await runtime.ImportServerOnlyAsync(new ServerOnlyImportRequest(GameFilesZipPath: zip, LoginKeysPath: keys), "admin");
            Assert.NotNull(partial);
            Assert.False(partial.Ok);
            Assert.Contains("not ready", partial.Message);
            Assert.Contains("Game.patched.steam.exe", partial.Message);
            Assert.True(File.Exists(Path.Combine(repo.Path, "data", "game-files.zip")));
            Assert.True(File.Exists(Path.Combine(repo.Path, "data", "login-keys.json")));
            Assert.False(runtime.IsServerOnly);
            var constants = File.ReadAllText(Path.Combine(repo.Path, "data", "client-constants.json"));
            using (var document = JsonDocument.Parse(constants))
            {
                Assert.Equal(new string('0', 64), document.RootElement.GetProperty("GgpkRootHash").GetString());
                Assert.Equal(new string('A', 128), document.RootElement.GetProperty("HncMask").GetString());
            }

            // A prepared patched executable can be placed directly when keys and data are already there.
            Directory.CreateDirectory(Path.Combine(repo.Path, "data", "server-only"));
            File.WriteAllText(Path.Combine(repo.Path, "data", "server-only", "Game.patched.steam.exe"), "PATCHED-STEAM-EXE");
            var enabled = await runtime.EnableServerOnlyAsync("admin");
            Assert.True(enabled!.Ok, enabled.Message);
            Assert.True(runtime.IsServerOnly);
            status = (await runtime.StatusAsync()).ServerOnly;
            Assert.True(status.Enabled);
            Assert.True(status.Ready);
            Assert.Empty(status.Missing);
            Assert.True(File.Exists(status.ModePath));

            int relayPort = FreePort();
            var saved = await runtime.SaveNetworkAsync(new NetworkRequest(true, "10.0.0.5", "10.0.0.5", 21493, 16112, 13995, relayPort), "admin");
            Assert.True(saved!.Ok, saved.Message);
            var network = await runtime.NetworkStateAsync();
            Assert.True(network.ServerOnly);
            Assert.Equal("Steam", network.ClientLayout);
            Assert.Null(network.PackProblem);
            var pack = await runtime.BuildPlayerPackAsync("admin");
            Assert.True(pack.Ok, pack.Message);
            try
            {
                using var zipResult = ZipFile.OpenRead(pack.FilePath!);
                using (var exe = new StreamReader(zipResult.GetEntry("Game.patched.exe")!.Open()))
                    Assert.Equal("PATCHED-STEAM-EXE", exe.ReadToEnd());
                Assert.NotNull(zipResult.GetEntry("Bundles2/gateway_list.txt"));
                using (var readme = new StreamReader(zipResult.GetEntry("README.txt")!.Open()))
                {
                    string text = readme.ReadToEnd();
                    Assert.Contains("Steam layout", text);
                    Assert.Contains("--patching-server 10.0.0.5:" + relayPort, text);
                }
            }
            finally { File.Delete(pack.FilePath!); }

            var disabled = await runtime.DisableServerOnlyAsync("admin");
            Assert.True(disabled!.Ok, disabled.Message);
            Assert.False(runtime.IsServerOnly);
            string patchedPath = Path.Combine(repo.Path, "data", "server-only", "Game.patched.steam.exe");
            string keysPath = Path.Combine(repo.Path, "data", "login-keys.json");
            string modePath = Path.Combine(repo.Path, "data", "server-only", "mode.json");
            Assert.True(File.Exists(patchedPath));

            // A failed import after replacing keys must roll back the keys, patched executable and mode marker.
            string oldKeys = File.ReadAllText(keysPath);
            File.WriteAllText(patchedPath, "OLD-PATCHED");
            File.WriteAllText(modePath, "old-mode");
            var newKeys = new Dictionary<string, string>();
            foreach (string name in new[] { "dsaP", "dsaQ", "dsaG", "dsaY", "dsaX", "serverStaticPrivate", "clientStaticPublic" })
                newKeys[name] = new string('2', 128);
            string newKeysPath = Path.Combine(sources.Path, "new-keys.json");
            File.WriteAllText(newKeysPath, JsonSerializer.Serialize(newKeys));
            string badPatched = Path.Combine(sources.Path, "bad-patched.exe");
            File.WriteAllText(badPatched, "BAD-PATCHED");
            var failed = await runtime.ImportServerOnlyAsync(new ServerOnlyImportRequest(PatchedExePath: badPatched, LoginKeysPath: newKeysPath), "admin");
            Assert.NotNull(failed);
            Assert.False(failed.Ok);
            Assert.Equal(oldKeys, File.ReadAllText(keysPath));
            Assert.Equal("OLD-PATCHED", File.ReadAllText(patchedPath));
            Assert.Equal("old-mode", File.ReadAllText(modePath));
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    static void MakeRelease(string repo)
    {
        string launcher = OperatingSystem.IsWindows() ? "LocalExile.exe" : "LocalExile";
        File.WriteAllText(Path.Combine(repo, launcher), "not executed in this test");
        File.WriteAllText(Path.Combine(repo, "release.json"), """{"version":"0.10.0-beta","client":"3.29.3c"}""");
        Directory.CreateDirectory(Path.Combine(repo, "app"));
        foreach (string tool in new[] { "GameServer.Patch", "GameServer.Gateway", "GameServer.Auth" })
            File.WriteAllText(Path.Combine(repo, "app", OperatingSystem.IsWindows() ? tool + ".exe" : tool), "not executed in this test");
        Directory.CreateDirectory(Path.Combine(repo, "sql", "updates", "client"));
        File.WriteAllText(Path.Combine(repo, "sql", "updates", "client", "client_constants.sql"),
            "INSERT INTO \"client_constants\" VALUES (0, '" + new string('A', 128) + "');");
    }

    static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
