namespace TicketBooking.Api.Modules.Bookings;

/// <summary>Süresi dolan Pending rezervasyonları Expired yapar ve tuttukları koltukları satışa geri açar.</summary>
public sealed class HoldExpirationWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<TicketingOptions> options,
    ILogger<HoldExpirationWorker> logger)
    : PeriodicWorker(scopeFactory, logger)
{
    protected override TimeSpan Interval => options.Value.HoldExpirationInterval;

    protected override async Task RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var expired = await services.GetRequiredService<BookingService>().ExpireOverdueAsync(100, cancellationToken);
        if (expired > 0)
            Logger.LogInformation("{Count} rezervasyonun süresi doldu; koltuklar serbest bırakıldı.", expired);
    }
}
