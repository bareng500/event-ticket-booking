namespace TicketBooking.Api.Modules.Payments;

/// <summary>Sonucu belirsiz kalan ödemeleri periyodik olarak sağlayıcıdan sorgulayıp sonuçlandırır.</summary>
public sealed class PaymentReconciliationWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<TicketingOptions> options,
    ILogger<PaymentReconciliationWorker> logger)
    : PeriodicWorker(scopeFactory, logger)
{
    protected override TimeSpan Interval => options.Value.PaymentReconciliationInterval;

    protected override async Task RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var count = await services.GetRequiredService<PaymentService>().ReconcileStalePaymentsAsync(cancellationToken);
        if (count > 0)
            Logger.LogInformation("{Count} belirsiz ödeme mutabakatla sonuçlandırıldı.", count);
    }
}
