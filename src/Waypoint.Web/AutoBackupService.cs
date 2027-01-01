using Microsoft.Extensions.Hosting;

namespace Waypoint.Web;

/// <summary>Keeps the panel's persisted scheduled-backup setting moving while the web host runs.</summary>
public sealed class AutoBackupService(WebRuntime runtime) : BackgroundService
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    await runtime.CheckDueAutoBackupAsync(cancellation: stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
                    or System.ComponentModel.Win32Exception or ArgumentException or TimeoutException)
                {
                    runtime.Logs.Write($"Scheduled backup check failed: {e.Message}", Severity.Warning);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
