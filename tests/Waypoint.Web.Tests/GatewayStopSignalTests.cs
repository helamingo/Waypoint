using System.IO.Pipes;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class GatewayStopSignalTests
{
    static int FakePid() => Random.Shared.Next(100_000, 900_000);

    [Fact]
    public async Task Sends_the_same_user_stop_signal_the_gateway_listens_for()
    {
        int pid = FakePid();
        using var server = new NamedPipeServerStream(GatewayStopSignal.PipeName(pid), PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Task waiting = server.WaitForConnectionAsync();
        Assert.True(await GatewayStopSignal.SendAsync(pid, TimeSpan.FromSeconds(5)));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_missing_gateway_pipe_returns_false_without_throwing()
    {
        Assert.False(await GatewayStopSignal.SendAsync(FakePid(), TimeSpan.FromMilliseconds(250)));
    }
}
