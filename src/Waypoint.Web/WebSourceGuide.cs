using Launcher.Core;

namespace Waypoint.Web;

public sealed partial class WebRuntime
{
    /// <summary>Test hook: a local git repository used instead of LocalExile's public address.</summary>
    internal static string SourceUpstreamUrl { get; set; } = GitRepositoryProbe.UpstreamUrl;

    public async Task<WebOperationResult?> CloneSourceCheckoutAsync(string? folder, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (HasLocalExile)
            return new(false, L.Text("This folder already has LocalExile."), Snapshot);
        if (string.IsNullOrWhiteSpace(folder))
            return new(false, L.Text("Enter a folder path for the new source checkout."), Snapshot);
        string target;
        try { target = Path.GetFullPath(folder.Trim()); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(false, L.Text("The folder path is not valid: {0}", e.Message), Snapshot);
        }
        string repoFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RepoPath));
        string dataFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.DataDirectory));
        if (string.Equals(target, repoFull, StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(repoFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || string.Equals(target, dataFull, StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(dataFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return new(false, L.Text("Choose a new folder outside the current checkout and the panel data folder."), Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        if (!await EnterAsync(L.Text("Clone source checkout")).ConfigureAwait(false))
            return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            SetProgress(L.Text("Cloning LocalExile…"));
            AppendOutput($"> git clone {SourceUpstreamUrl} {target}");
            await SetupSequence.CloneAsync(SourceUpstreamUrl, target, line =>
            {
                AppendOutput(line);
                SetProgress(line);
            }, abort.Token).ConfigureAwait(false);
            string message = L.Text("LocalExile cloned into {0}. Start Waypoint.Web with --repo {0} to manage it.", target);
            AppendOutput(message);
            Audit.Write(user, null, "source:clone", "ok", target);
            return new(true, message, Snapshot);
        }
        catch (OperationCanceledException)
        {
            Audit.Write(user, null, "source:clone", "cancelled", target);
            return new(false, L.Text("Clone cancelled; the partial checkout was removed."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or ArgumentException)
        {
            LastFailure = e.Message;
            AppendOutput($"Clone source checkout: failed: {e.Message}");
            Audit.Write(user, null, "source:clone", "failed", $"{target}: {e.Message}");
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
