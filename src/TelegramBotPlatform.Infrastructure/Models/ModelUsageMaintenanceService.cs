namespace TelegramBotPlatform.Infrastructure.Models;

/// <summary>
/// Deletes usage rows belonging to a month that has completed — at startup, and then on a timer.
/// <para>
/// A <em>live</em> bot's row needs no sweep: the next attempt it makes resets the counters before applying
/// its increment. This exists for the rows nothing writes to again — a removed bot's, chiefly — which would
/// otherwise sit there forever, since no per-bot read addresses a bot that no longer exists. Without it
/// "completed months are not retained" would be true only of bots that kept working.
/// </para>
/// <para>
/// A sweep that fails is logged and retried on the next tick rather than taken as fatal. Nothing depends on
/// it being timely: the figures a live bot reports are correct whether or not it has run, so a database
/// hiccup here must not take the host down with it.
/// </para>
/// </summary>
public sealed class ModelUsageMaintenanceService(
    IServiceScopeFactory scopeFactory,
    IOptions<ModelOptions> options,
    ILogger<ModelUsageMaintenanceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.UsagePurgeInterval);

        try
        {
            do
            {
                await Purge(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // The host is shutting down.
        }
    }

    private async Task Purge(CancellationToken cancellationToken)
    {
        try
        {
            // Its own scope: this is a singleton hosted service and the store wraps a scoped DbContext.
            await using var scope = scopeFactory.CreateAsyncScope();

            var purged = await scope.ServiceProvider
                .GetRequiredService<IModelUsageStore>()
                .PurgeCompletedMonths(cancellationToken);

            if (purged > 0)
            {
                logger.LogInformation("Purged {Count} usage record(s) from completed months.", purged);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                "Could not purge completed-month usage records: {ExceptionType}: {Reason}",
                exception.GetType().Name, exception.Message);
        }
    }
}