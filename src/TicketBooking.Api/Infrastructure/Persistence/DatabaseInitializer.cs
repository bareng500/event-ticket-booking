namespace TicketBooking.Api.Infrastructure.Persistence;

/// <summary>
/// Şemayı oluşturur ve demo verisini ekler. Birden çok replika aynı anda açılabileceği için iş
/// dağıtık kilit altında yapılır: şemayı yalnızca bir replika oluşturur, diğerleri sırasını bekler
/// ve işin zaten yapıldığını görür.
/// </summary>
public sealed class DatabaseInitializer(
    IServiceScopeFactory scopeFactory,
    IDistributedLock distributedLock,
    TimeProvider clock,
    ILogger<DatabaseInitializer> logger)
{
    private const string InitLockKey = "ticketing:lock:db-init";
    private const int MaxAttempts = 15;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await InitializeOnceAsync(cancellationToken);
                return;
            }
            catch (Exception ex) when (attempt < MaxAttempts && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Veritabanı/Redis henüz hazır değil ({Attempt}/{MaxAttempts}): {Message}",
                    attempt, MaxAttempts, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
    }

    private async Task InitializeOnceAsync(CancellationToken cancellationToken)
    {
        await using var initLock = await distributedLock.TryAcquireAsync(
                                       InitLockKey, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30), cancellationToken)
                                   ?? throw new TimeoutException("Veritabanı başlatma kilidi alınamadı.");

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Demo amaçlı EnsureCreated. Gerçek projede EF Core migration'ları kullanılmalıdır.
        if (await db.Database.EnsureCreatedAsync(cancellationToken))
            logger.LogInformation("Veritabanı şeması oluşturuldu.");

        await DemoDataSeeder.SeedAsync(db, clock, logger, cancellationToken);
    }
}

internal static class DemoDataSeeder
{
    public static async Task SeedAsync(AppDbContext db, TimeProvider clock, ILogger logger, CancellationToken cancellationToken)
    {
        if (await db.Events.AnyAsync(cancellationToken))
            return;

        var now = clock.GetUtcNow();
        var ev = new Event
        {
            Id = Guid.NewGuid(),
            Name = "Demo Konser",
            Venue = "Demo Arena, İstanbul",
            // 30 gün sonra 21:00 (TSİ) = 18:00 UTC
            StartsAt = new DateTimeOffset(now.UtcDateTime.Date.AddDays(30).AddHours(18), TimeSpan.Zero),
            CreatedAt = now
        };

        var seats = SeatLayout.Generate(ev.Id,
        [
            new SectionLayout("VIP", Rows: 2, SeatsPerRow: 10, Price: 2500m),
            new SectionLayout("Parter", Rows: 5, SeatsPerRow: 20, Price: 1200m),
            new SectionLayout("Balkon", Rows: 4, SeatsPerRow: 15, Price: 600m)
        ]);

        db.Events.Add(ev);
        db.Seats.AddRange(seats);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Demo etkinliği eklendi: {EventName} ({SeatCount} koltuk), Id={EventId}",
            ev.Name, seats.Count, ev.Id);
    }
}
