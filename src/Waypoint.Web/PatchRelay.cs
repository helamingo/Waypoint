using System.Net;
using System.Net.Sockets;
using Launcher.Core;

namespace Waypoint.Web;

/// <summary>
/// Small raw TCP forwarder for remote clients' patching protocol: LocalExile's GameServer.Patch listens only on
/// 127.0.0.1:&lt;Patch.Port&gt;, so remote players cannot reach it directly. When the operator enables remote players, the
/// panel listens on one explicitly chosen port and forwards each byte to that loopback port; it does not parse or
/// change the protocol and connects nowhere else. Off unless enabled and saved on the Connect page.
/// </summary>
public sealed class PatchRelay : IDisposable
{
    readonly object _gate = new();
    TcpListener? _listener;
    CancellationTokenSource? _stopping;
    int _active;

    public bool Running
    {
        get { lock (_gate) return _listener is not null; }
    }

    public int ListenPort { get; private set; }
    public int TargetPort { get; private set; }
    public string? Error { get; private set; }

    public void Apply(bool enabled, int listenPort, int targetPort)
    {
        lock (_gate)
        {
            if (!enabled)
            {
                StopLocked();
                Error = null;
                return;
            }
            if (_listener is not null && ListenPort == listenPort && TargetPort == targetPort) return;
            StopLocked();
            try
            {
                if (listenPort is < 1 or > 65535 || targetPort is < 1 or > 65535)
                    throw new ArgumentOutOfRangeException(nameof(listenPort), L.Text("Ports must be 1 to 65535."));
                var listener = new TcpListener(IPAddress.Any, listenPort);
                listener.Start();
                var stopping = new CancellationTokenSource();
                _listener = listener;
                _stopping = stopping;
                ListenPort = listenPort;
                TargetPort = targetPort;
                Error = null;
                _ = AcceptLoopAsync(listener, targetPort, stopping.Token);
            }
            catch (Exception e) when (e is SocketException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
            {
                _listener = null;
                _stopping = null;
                ListenPort = listenPort;
                TargetPort = targetPort;
                Error = e.Message;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
            Error = null;
        }
    }

    void StopLocked()
    {
        var listener = _listener;
        var stopping = _stopping;
        _listener = null;
        _stopping = null;
        try { stopping?.Cancel(); } catch (ObjectDisposedException) { }
        try { listener?.Stop(); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        stopping?.Dispose();
    }

    async Task AcceptLoopAsync(TcpListener listener, int targetPort, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (stop.IsCancellationRequested) break; continue; }
            if (Interlocked.Increment(ref _active) > 64)
            {
                Interlocked.Decrement(ref _active);
                client.Dispose();
                continue;
            }
            _ = ForwardAsync(client, targetPort, stop);
        }
    }

    async Task ForwardAsync(TcpClient client, int targetPort, CancellationToken stop)
    {
        try
        {
            client.NoDelay = true;
            using var upstream = new TcpClient { NoDelay = true };
            await upstream.ConnectAsync(IPAddress.Loopback, targetPort, stop).ConfigureAwait(false);
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop);
            using var downstream = client.GetStream();
            using var target = upstream.GetStream();
            var toServer = PumpAsync(downstream, target, connection.Token);
            var toClient = PumpAsync(target, downstream, connection.Token);
            await Task.WhenAny(toServer, toClient).ConfigureAwait(false);
            try { connection.Cancel(); } catch (ObjectDisposedException) { }
            try { await Task.WhenAll(toServer, toClient).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or TimeoutException or AggregateException or ObjectDisposedException) { }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException or ArgumentException)
        {
            // The server may be stopped, or the client went away before forwarding began: just close this connection.
        }
        finally
        {
            client.Dispose();
            Interlocked.Decrement(ref _active);
        }
    }

    static async Task PumpAsync(NetworkStream from, NetworkStream to, CancellationToken stop)
    {
        byte[] buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                int read = await from.ReadAsync(buffer, stop).ConfigureAwait(false);
                if (read == 0) break;
                await to.WriteAsync(buffer.AsMemory(0, read), stop).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            StopLocked();
            Error = null;
        }
    }
}
