using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.PlexReconciler.Runtime;

/// <summary>
/// Runs <see cref="ShokoWatchTrigger.CheckDueAsync"/> when something is due. It wakes every few seconds at most and
/// reads Shoko's cache only when a check is due, so it costs next to nothing while no watch waits.
/// </summary>
public sealed class ShokoWatchTriggerLoop(ShokoWatchTrigger trigger, TimeProvider time, ILogger<ShokoWatchTriggerLoop> logger)
    : BackgroundService
{
    /// <summary>How long the loop sleeps when nothing is due, and the longest it sleeps at all.</summary>
    internal static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(DelayFor(trigger.NextDueAt, time.GetUtcNow()), time, stoppingToken).ConfigureAwait(false);
                try
                {
                    await trigger.CheckDueAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("A watch saved in Shoko could not be checked ({Error})", PositionErrors.TextOf(ex));
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // graceful shutdown
        }
    }

    internal static TimeSpan DelayFor(DateTimeOffset? nextDue, DateTimeOffset now) =>
        nextDue is { } due && due - now is { } wait && wait < Tick ? (wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(100)) : Tick;
}
