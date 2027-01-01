using Launcher.Core;

namespace Waypoint.Web;

public sealed partial class WebRuntime
{
    public Task<WebOperationResult?> UseKeptClientAsync(string name, CancellationToken cancellation = default, string? actor = null) =>
        RunKeptClientActionAsync(name, use: true, cancellation, actor);

    public Task<WebOperationResult?> DeleteKeptClientAsync(string name, CancellationToken cancellation = default, string? actor = null) =>
        RunKeptClientActionAsync(name, use: false, cancellation, actor);

    async Task<WebOperationResult?> RunKeptClientActionAsync(string name, bool use, CancellationToken cancellation, string? actor)
    {
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string title = use ? "Use kept game client" : "Delete kept game client";
        if (!await EnterAsync(L.Text(title)).ConfigureAwait(false))
            return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            var kept = ClientVersions.Kept(RepoPath).FirstOrDefault(k => string.Equals(k.Name, name, StringComparison.Ordinal));
            if (kept is null) return new(false, L.Text("That kept game client was not found."), Snapshot);
            if (use && kept.HalfWayTo is not null)
                return new(false, L.Text("This copy was set aside half-way to another version, so it is not whole and cannot be used."), Snapshot);
            SetProgress(L.Text("Checking running services…"));
            var inspection = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            if (!inspection.Ok || inspection.Snapshot is null)
            {
                AppendOutput("Inspect failed: " + (inspection.Error ?? ""));
                return new(false, InspectFailedMessage, Snapshot);
            }
            var before = inspection.Snapshot;
            if (before is { HasServers: true } or { GameRunning: true } || DirectServersRunning || _installProcess is { HasExited: false })
                return new(false, L.Text("Stop the game and all LocalExile servers before changing the game client."), before);
            string label = kept.Version ?? kept.Name;
            AppendOutput($"> {title}: {kept.Name}");
            if (use)
            {
                SetProgress(L.Text("Switching game client…"));
                await Task.Run(() => ClientVersions.Use(RepoPath, kept.Name), CancellationToken.None).ConfigureAwait(false);
                AppendOutput($"Now using kept game client {label}.");
                Audit.Write(user, null, "client:kept-use", "ok", $"{kept.Name} ({kept.Version ?? "?"})");
                var after = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
                return new(true, L.Text("{0} is in use now. The version it replaced is kept.", label), after.Snapshot ?? Snapshot);
            }
            SetProgress(L.Text("Deleting kept game client…"));
            await Task.Run(() => ClientVersions.Delete(RepoPath, kept.Name), CancellationToken.None).ConfigureAwait(false);
            AppendOutput($"Deleted kept game client {label}.");
            Audit.Write(user, null, "client:kept-delete", "ok", $"{kept.Name} ({kept.Version ?? "?"})");
            var refreshed = await InspectWithinGateAsync(abort.Token).ConfigureAwait(false);
            return new(true, L.Text("Kept game client deleted."), refreshed.Snapshot ?? Snapshot);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || cancellation.IsCancellationRequested)
        {
            Audit.Write(user, null, use ? "client:kept-use" : "client:kept-delete", "cancelled", name);
            return new(false, L.Text("The operation was cancelled."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or ArgumentException)
        {
            LastFailure = e.Message;
            AppendOutput($"{title}: failed: {e.Message}");
            Audit.Write(user, null, use ? "client:kept-use" : "client:kept-delete", "failed", $"{name}: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally
        {
            Volatile.Write(ref _activeCancel, null);
            Changed?.Invoke();
            Leave();
        }
    }
}
