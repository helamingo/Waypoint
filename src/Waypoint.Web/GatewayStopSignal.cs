using System.Globalization;
using System.IO.Pipes;

namespace Waypoint.Web;

/// <summary>Sends the same-user stop signal the Gateway listens for on
/// <c>LocalExile.Gateway.Stop.&lt;pid&gt;</c> (GatewayControl.ListenForStopAsync), so it can save unsaved player
/// progress and shut down instead of being terminated. Works on Windows and Linux through named pipes.</summary>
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
}
