namespace TicketBooking.Api.Infrastructure.Outbox;

/// <summary>
/// Outbox mesajlarını işler. <c>SELECT ... FOR UPDATE SKIP LOCKED</c> sayesinde birden çok replika aynı anda
/// çalışsa bile bir mesajı aynı anda yalnızca biri işler; diğerleri kilitli satırları atlayıp devam eder.
/// Teslim garantisi: en-az-bir-kez. Tüketiciler idempotenttir.
/// </summary>
public sealed class OutboxProcessor(
    IServiceScopeFactory scopeFactory,
    IOptions<TicketingOptions> options,
    ILogger<OutboxProcessor> logger)
    : PeriodicWorker(scopeFactory, logger)
{
    private const int BatchSize = 20;
    private const int MaxAttempts = 10;

    protected override TimeSpan Interval => options.Value.OutboxPollInterval;

    protected override async Task RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var clock = services.GetRequiredService<TimeProvider>();
        var handlers = services.GetServices<IOutboxMessageHandler>().ToList();
        var now = clock.GetUtcNow();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var batch = await db.OutboxMessages
            .FromSql($"""
                SELECT * FROM "OutboxMessages"
                WHERE "ProcessedAt" IS NULL AND "NextAttemptAt" <= {now}
                ORDER BY "OccurredAt"
                LIMIT {BatchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);

        if (batch.Count == 0)
            return;

        foreach (var message in batch)
        {
            try
            {
                foreach (var handler in handlers.Where(h => h.CanHandle(message.Type)))
                    await handler.HandleAsync(message, cancellationToken);

                message.ProcessedAt = clock.GetUtcNow();
                message.LastError = null;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                message.Attempts++;
                message.LastError = ex.Message.Length > 2000 ? ex.Message[..2000] : ex.Message;
                // Üstel geri çekilme (2, 4, 8 ... sn). Çok denenen "zehirli" mesaj uzun süre bekletilir.
                message.NextAttemptAt = clock.GetUtcNow() + (message.Attempts >= MaxAttempts
                    ? TimeSpan.FromDays(1)
                    : TimeSpan.FromSeconds(Math.Pow(2, message.Attempts)));
                Logger.LogWarning(ex, "Outbox mesajı işlenemedi: {MessageId} ({Type}), deneme {Attempts}",
                    message.Id, message.Type, message.Attempts);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
