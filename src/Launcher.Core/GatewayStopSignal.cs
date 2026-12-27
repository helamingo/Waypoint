using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;

namespace Launcher.Core;

public enum GatewayStopOutcome { AlreadyStopped, Stopped, NotSignaled, TimedOut }

/// <summary>Sends the same-user stop signal the Gateway listens for on <c>LocalExile.Gateway.Stop.&lt;pid&gt;</c>
/// (GatewayControl.ListenForStopAsync), so it can save unsaved player progress and shut down instead of being
/// terminated. Works on Windows and Linux through named pipes. Shared by desktop Waypoint and Waypoint Web, together
/// with locating the release Gateway processes belonging to an install.</summary>
public static class GatewayStopSignal
{
    public const string Prefix = "LocalExile.Gateway.Stop.";

    public static string PipeName(int pid) => Prefix + pid.ToString(CultureInfo.InvariantCulture);

    /// <summary>Connects to the Gateway's stop pipe and disconnects; the server cancels its shutdown token on accept.
    /// Returns false when the pipe is missing, not ours or does not answer within <paramref name="timeout"/>.</summary>
    public static async Task<bool> SendAsync(int pid, TimeSpan timeout, CancellationToken cancellation = default)
    {
        if (pid <= 0) return false;
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            wait.CancelAfter(timeout > TimeSpan.Zero ? timeout : TimeSpan.FromSeconds(2));
            using var client = new NamedPipeClientStream(".", PipeName(pid), PipeDirection.Out, PipeOptions.Asynchronous);
            await client.ConnectAsync(wait.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException or TimeoutException
            or PlatformNotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Whether a process with this id is still running.</summary>
    public static bool IsAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Asks one Gateway process to stop through its stop pipe and waits up to <paramref name="grace"/> for it to
    /// exit. The optional callback receives the same user-facing progress lines on every platform.</summary>
    public static async Task<GatewayStopOutcome> StopAsync(int pid, TimeSpan grace, Action<string>? output = null,
        CancellationToken cancellation = default)
    {
        if (!IsAlive(pid)) return GatewayStopOutcome.AlreadyStopped;
        bool signaled = await SendAsync(pid, TimeSpan.FromSeconds(3), cancellation).ConfigureAwait(false);
        if (!signaled)
        {
            output?.Invoke($"Gateway PID {pid}: the graceful stop signal did not answer.");
            return GatewayStopOutcome.NotSignaled;
        }
        output?.Invoke($"Gateway PID {pid}: asked to stop gracefully.");
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < grace)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!IsAlive(pid))
            {
                output?.Invoke($"Gateway PID {pid} stopped gracefully.");
                return GatewayStopOutcome.Stopped;
            }
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
        if (!IsAlive(pid))
        {
            output?.Invoke($"Gateway PID {pid} stopped gracefully.");
            return GatewayStopOutcome.Stopped;
        }
        output?.Invoke($"Gateway PID {pid} did not stop within the grace period; LocalExile stop will finish it.");
        return GatewayStopOutcome.TimedOut;
    }

    /// <summary>The Gateway processes of a release install folder (<c>app/GameServer.Gateway</c>) that are still running,
    /// matched by executable path the same way <c>LocalExile stop</c> finds its servers.</summary>
    public static IReadOnlyList<int> RunningIn(string folder)
    {
        string executable = Path.GetFullPath(Path.Combine(folder, "app", OperatingSystem.IsWindows() ? "GameServer.Gateway.exe" : "GameServer.Gateway"));
        var expected = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        expected.Add(executable);
        try { expected.Add(ResolvedPath(new FileInfo(executable))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        var pids = new HashSet<int>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    string? path = process.MainModule?.FileName;
                    if (path is not null && expected.Contains(path)) pids.Add(process.Id);
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException or ArgumentException) { }
            }
        }
        pids.Remove(Environment.ProcessId);
        return [.. pids.Order()];
    }

    /// <summary>Asks every release Gateway running in <paramref name="folder"/> to stop gracefully and waits for each.
    /// Returns the number of Gateways that were not stopped within <paramref name="grace"/>.</summary>
    public static async Task<int> StopRunningInAsync(string folder, TimeSpan grace, Action<string>? output = null,
        CancellationToken cancellation = default)
    {
        int failed = 0;
        foreach (int pid in RunningIn(folder))
        {
            var outcome = await StopAsync(pid, grace, output, cancellation).ConfigureAwait(false);
            if (outcome is GatewayStopOutcome.NotSignaled or GatewayStopOutcome.TimedOut) failed++;
        }
        return failed;
    }

    static string ResolvedPath(FileSystemInfo file)
    {
        var parent = Directory.GetParent(file.FullName);
        if (parent is null) return file.FullName;
        if (file.ResolveLinkTarget(returnFinalTarget: true) is { } target) return ResolvedPath(target);
        return Path.Combine(ResolvedPath(parent), file.Name);
    }
}
