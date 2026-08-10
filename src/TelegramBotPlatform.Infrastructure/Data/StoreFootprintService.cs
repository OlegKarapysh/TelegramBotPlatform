namespace TelegramBotPlatform.Infrastructure.Data;

/// <summary>
/// Measures every bot store on an interval and records the figure in the catalog.
/// <para>
/// A sweep rather than a check on the statement path, and that is the whole decision: measuring a schema's
/// size is a catalog aggregation, not a lookup, so evaluating it before every write would tax the path this
/// feature otherwise works to bound — against a limit that is a safety bound, not a billing one. The cost is
/// that a store can overshoot by one interval's worth of writing, which is accepted.
/// </para>
/// <para>
/// The figure written here is the same one the footprint gate compares against and the same one the admin
/// API reports, so what refuses a write and what an operator sees cannot disagree.
/// </para>
/// </summary>
public sealed class StoreFootprintService(
    IServiceScopeFactory scopeFactory,
    IBotStoreProvider provider,
    IOptions<DataOptions> options,
    ILogger<StoreFootprintService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.FootprintInterval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Sweep(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // A sweep that fails is a stale measurement, not an outage: writes keep being compared
                // against the last good figure. Never a reason to take the sweep down for good.
                logger.LogWarning(exception, "A bot store footprint sweep failed; the next one will retry.");
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken))
            {
                return;
            }
        }
    }

    private async Task Sweep(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IBotStoreCatalog>();

        foreach (var store in await catalog.List(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var bytes = await provider.MeasureFootprint(store.SchemaName, cancellationToken);
                await catalog.SetFootprint(store.Id, bytes, DateTime.UtcNow, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One unmeasurable store must not stop the others being measured.
                logger.LogWarning(
                    exception, "Could not measure the footprint of store {StoreId}; leaving the last figure.", store.Id);
            }
        }
    }
}