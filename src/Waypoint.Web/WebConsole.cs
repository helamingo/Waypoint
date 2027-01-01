using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Core;

namespace Waypoint.Web;

public sealed record WebConsoleSendResult(bool Ok, IReadOnlyList<string> Lines);

public sealed record WebGameStatusResult(bool Ok, string Summary);

public sealed partial class WebRuntime
{
    readonly object _clientBridgeLock = new();
    ClientControlBridge? _clientBridge;

    /// <summary>The checkout has the Python client control bridge scripts/dev/client_control.py.</summary>
    public bool HasClientControlBridge => IsCheckout && !IsRelease
        && File.Exists(Path.Combine(RepoPath, "scripts", "dev", "client_control.py"));

    ClientControlBridge ClientBridge()
    {
        lock (_clientBridgeLock) return _clientBridge ??= new ClientControlBridge(RepoPath);
    }

    void DisposeClientBridge()
    {
        ClientControlBridge? bridge;
        lock (_clientBridgeLock)
        {
            bridge = _clientBridge;
            _clientBridge = null;
        }
        bridge?.Dispose();
    }

    /// <summary>
    /// Sends a Gateway chat command (or a chat line) to the in-game character through the shared client control bridge
    /// (scripts/dev/client_control.py --stdio, Python with Frida), as desktop Waypoint does on a source checkout. The
    /// result carries the Gateway's chat replies or the bridge's error. Release installs copy commands only.
    /// </summary>
    public async Task<WebConsoleSendResult> SendGameCommandAsync(string? text, string? actor = null)
    {
        string line = (text ?? "").Trim();
        if (line.Length == 0) return new(false, [L.Text("Enter a command or chat message to send.")]);
        if (!HasClientControlBridge)
            return new(false, [L.Text("Sending commands to the game needs a LocalExile source checkout with the client control bridge.")]);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        try
        {
            var result = await ClientBridge().SendAsync(line).ConfigureAwait(false);
            var (ok, lines) = ClientControlBridge.Replies(result);
            Audit.Write(user, null, "console:send", ok ? "ok" : "failed", ok ? line : $"{line}: {string.Join("; ", lines)}");
            return new(ok, lines);
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException or IOException or JsonException or System.ComponentModel.Win32Exception)
        {
            Audit.Write(user, null, "console:send", "failed", $"{line}: {e.Message}");
            return new(false, [e.Message]);
        }
    }

    /// <summary>The client control bridge's game:status: whether the client runs, its screen and character.</summary>
    public async Task<WebGameStatusResult> GameStatusAsync()
    {
        if (!HasClientControlBridge)
            return new(false, L.Text("Sending commands to the game needs a LocalExile source checkout with the client control bridge."));
        try
        {
            var status = await ClientBridge().StatusAsync().ConfigureAwait(false);
            if (status["ok"]?.GetValue<bool>() != true)
                return new(false, L.Text("bridge: {0}", status["error"]?.ToString() ?? status.ToJsonString()));
            var result = status["result"];
            if (result?["running"]?.GetValue<bool>() != true) return new(true, L.Text("client not running"));
            string screen = result["screen"]?.ToString() ?? "?";
            return new(true, result["character"] is { } character
                ? L.Text("client: {0}, {1}", screen, character)
                : L.Text("client: {0}", screen));
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException or IOException or JsonException or System.ComponentModel.Win32Exception)
        {
            return new(false, e.Message);
        }
    }
}
