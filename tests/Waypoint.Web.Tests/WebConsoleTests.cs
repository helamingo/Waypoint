using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebConsoleTests
{
    const string FakeBridge = """
        import json, sys
        for line in sys.stdin:
            request = json.loads(line)
            command = request.get("command")
            if command == "game:status":
                print(json.dumps({"ok": True, "result": {"running": True, "screen": "in_game", "character": "TestChar"}}), flush=True)
            elif command in ("command", "chat"):
                text = request.get("text", "")
                if text == "/fail":
                    print(json.dumps({"ok": False, "error": "client not running"}), flush=True)
                else:
                    print(json.dumps({"ok": True, "result": {"replies": ["reply to " + text]}}), flush=True)
            else:
                print(json.dumps({"ok": False, "error": "unknown"}), flush=True)
        """;

    static WebRuntime Runtime(string repo, string data) =>
        new(WebOptions.Parse(["--repo", repo, "--data", data, "--listen", "http://127.0.0.1:0"]), new AuditLog(data));

    static void MakeCheckout(string repo, bool withBridge = true)
    {
        Directory.CreateDirectory(Path.Combine(repo, "scripts", "dev"));
        File.WriteAllText(Path.Combine(repo, "GameServer.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(repo, "scripts", "dev", "live.ps1"), "# test checkout\n");
        if (withBridge) File.WriteAllText(Path.Combine(repo, "scripts", "dev", "client_control.py"), FakeBridge);
    }

    [Fact]
    public async Task Source_checkout_sends_commands_and_reads_game_status_through_the_client_control_bridge()
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        string data = Path.Combine(root.Path, "data");
        MakeCheckout(repo);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = Runtime(repo, data);
            Assert.True(runtime.HasClientControlBridge);

            var empty = await runtime.SendGameCommandAsync("   ", "admin");
            Assert.False(empty.Ok);
            Assert.Contains("Enter a command", empty.Lines.Single());

            var command = await runtime.SendGameCommandAsync("/item Test", "admin");
            Assert.True(command.Ok);
            Assert.Equal("reply to /item Test", command.Lines.Single());
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "console:send" && e.Result == "ok" && e.Detail == "/item Test" && e.User == "admin");

            var chat = await runtime.SendGameCommandAsync("hello", "admin");
            Assert.True(chat.Ok);
            Assert.Equal("reply to hello", chat.Lines.Single());

            var failed = await runtime.SendGameCommandAsync("/fail", "admin");
            Assert.False(failed.Ok);
            Assert.Equal("client not running", failed.Lines.Single());
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "console:send" && e.Result == "failed" && e.Detail?.Contains("/fail") == true);

            var status = await runtime.GameStatusAsync();
            Assert.True(status.Ok);
            Assert.Contains("in_game", status.Summary);
            Assert.Contains("TestChar", status.Summary);

            // The persistent bridge keeps serving after an error and a status request.
            var again = await runtime.SendGameCommandAsync("/item Again", "admin");
            Assert.True(again.Ok);
            Assert.Equal("reply to /item Again", again.Lines.Single());
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public async Task Missing_bridge_script_and_non_checkout_folders_are_refused_without_starting_python()
    {
        using var root = new TempDirectory();
        string checkout = Path.Combine(root.Path, "checkout");
        string empty = Path.Combine(root.Path, "empty");
        MakeCheckout(checkout, withBridge: false);
        Directory.CreateDirectory(empty);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using (var runtime = Runtime(checkout, Path.Combine(root.Path, "data-checkout")))
            {
                Assert.False(runtime.HasClientControlBridge);
                var send = await runtime.SendGameCommandAsync("/item Test", "admin");
                Assert.False(send.Ok);
                Assert.Contains("source checkout with the client control bridge", send.Lines.Single());
                var status = await runtime.GameStatusAsync();
                Assert.False(status.Ok);
                Assert.Contains("source checkout with the client control bridge", status.Summary);
                Assert.DoesNotContain(runtime.Audit.ReadRecent(), e => e.Action == "console:send");
            }
            using (var runtime = Runtime(empty, Path.Combine(root.Path, "data-empty")))
            {
                Assert.False(runtime.HasClientControlBridge);
                var send = await runtime.SendGameCommandAsync("/item Test", "admin");
                Assert.False(send.Ok);
                Assert.Contains("source checkout with the client control bridge", send.Lines.Single());
            }
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }
}
