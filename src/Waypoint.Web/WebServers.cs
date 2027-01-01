using Launcher.Core;

namespace Waypoint.Web;

public enum WebServerAction { Start, Stop, Restart }

public sealed partial class WebRuntime
{
    /// <summary>The servers a source checkout's adapter starts and stops on their own (-Only / -Service).</summary>
    public static readonly string[] SourceServers = ["Patch", "Auth", "Gateway"];

    /// <summary>
    /// Starts, restarts or stops one server of a source checkout through the adapter's Start/Restart/Stop with its
    /// -Service selection, so the other servers keep running and the Gateway uses the adapter's graceful stop. Release
    /// installs have one launcher for all servers and are refused here. Audited as server:start/server:stop/server:restart
    /// with the server name in the detail.
    /// </summary>
    public async Task<WebOperationResult?> ServerActionAsync(string server, WebServerAction action,
        CancellationToken cancellation = default, string? actor = null)
    {
        if (!IsCheckout || IsRelease)
            return new(false, L.Text("Single-server controls are available on source checkouts only. Release installs start and stop all servers together."), Snapshot);
        string name = SourceServers.FirstOrDefault(s => s.Equals(server?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "";
        if (name.Length == 0)
            return new(false, L.Text("Unknown server: {0}", server ?? ""), Snapshot);
        (string adapter, string verb, string title) = action switch
        {
            WebServerAction.Start => ("Start", "start", L.Text("Start {0}", name)),
            WebServerAction.Stop => ("Stop", "stop", L.Text("Stop {0}", name)),
            _ => ("Restart", "restart", L.Text("Restart {0}", name)),
        };
        return await OperateAsync(adapter, title, cancellation: cancellation, actor: actor, displayTitle: title,
            service: name, auditAction: "server:" + verb, auditDetail: name).ConfigureAwait(false);
    }
}
