namespace TicketBooking.Api.Infrastructure.Idempotency;

/// <summary>Saklama süresi dolan idempotency kayıtlarını siler (idempotent DELETE; her replikada güvenle çalışır).</summary>
public sealed class IdempotencyCleanupWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<TicketingOptions> options,
    ILogger<IdempotencyCleanupWorker> logger)
    : PeriodicWorker(scopeFactory, logger)
{
    protected override TimeSpan Interval => options.Value.IdempotencyCleanupInterval;

    protected override async Task RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var purged = await services.GetRequiredService<IdempotencyStore>().PurgeExpiredAsync(cancellationToken);
        if (purged > 0)
            Logger.LogInformation("{Count} süresi dolmuş idempotency kaydı silindi.", purged);
    }
}
