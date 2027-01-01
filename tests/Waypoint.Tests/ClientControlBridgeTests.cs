using Launcher.Core;

namespace Waypoint.Tests;

public sealed class ClientControlBridgeTests : IDisposable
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
                    print(json.dumps({"ok": True, "result": {"replies": ["reply to " + text], "kind": command}}), flush=True)
            else:
                print(json.dumps({"ok": False, "error": "unknown"}), flush=True)
        """;

    readonly string _root = Path.Combine(Path.GetTempPath(), "waypoint-bridge-tests", Guid.NewGuid().ToString("N"));

    public ClientControlBridgeTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "scripts", "dev"));
        File.WriteAllText(Path.Combine(_root, "scripts", "dev", "client_control.py"), FakeBridge);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Sends_commands_and_chat_through_the_persistent_json_line_bridge()
    {
        using var bridge = new ClientControlBridge(_root);
        Assert.Equal(Path.Combine(_root, "scripts", "dev", "client_control.py"), bridge.Script);

        var status = await bridge.StatusAsync();
        Assert.True(status["ok"]!.GetValue<bool>());
        Assert.True(status["result"]!["running"]!.GetValue<bool>());
        Assert.Equal("in_game", status["result"]!["screen"]!.GetValue<string>());
        Assert.Equal("TestChar", status["result"]!["character"]!.GetValue<string>());

        var (commandOk, commandLines) = ClientControlBridge.Replies(await bridge.SendAsync("/item Test"));
        Assert.True(commandOk);
        Assert.Equal("reply to /item Test", Assert.Single(commandLines));

        var (chatOk, chatLines) = ClientControlBridge.Replies(await bridge.SendAsync("hello"));
        Assert.True(chatOk);
        Assert.Equal("reply to hello", Assert.Single(chatLines));

        var (failedOk, failedLines) = ClientControlBridge.Replies(await bridge.SendAsync("/fail"));
        Assert.False(failedOk);
        Assert.Equal("client not running", Assert.Single(failedLines));

        // The same process keeps serving requests after an error reply.
        var (againOk, againLines) = ClientControlBridge.Replies(await bridge.SendAsync("/item Again"));
        Assert.True(againOk);
        Assert.Equal("reply to /item Again", Assert.Single(againLines));
    }
}
