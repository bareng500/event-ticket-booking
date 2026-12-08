namespace TicketBooking.Api.Common;

/// <summary>Uygulama ayarları (appsettings.json → "Ticketing", ortam değişkeni → Ticketing__HoldDuration vb.).</summary>
public sealed class TicketingOptions
{
    public const string SectionName = "Ticketing";

    /// <summary>Koltukların ödeme için tutulma süresi. Bu süre içinde ödenmeyen rezervasyon "Expired" olur.</summary>
    public TimeSpan HoldDuration { get; set; } = TimeSpan.FromMinutes(10);

    public int MaxSeatsPerBooking { get; set; } = 10;

    public string Currency { get; set; } = "TRY";

    /// <summary>Koltuk kilidinin TTL'i: süreç çökse bile kilit bu süre sonunda kendiliğinden düşer.</summary>
    public TimeSpan SeatLockTtl { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Koltuk kilidi için bekleme. Kısa tutulur: aynı koltuk için yarışan istek hızla 409 alır.</summary>
    public TimeSpan SeatLockWait { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Rezervasyon kilidi (ödeme / iptal / süre aşımı / mutabakat işlemlerini serileştirir).</summary>
    public TimeSpan BookingLockTtl { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan BookingLockWait { get; set; } = TimeSpan.FromSeconds(3);

    public TimeSpan HoldExpirationInterval { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan OutboxPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan PaymentReconciliationInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Bu süreden uzun "Pending" kalan ödemeler sağlayıcıdan sorgulanıp sonuçlandırılır.</summary>
    public TimeSpan PaymentReconciliationAge { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan IdempotencyRetention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>"InProgress" idempotency kaydının sahibi çökerse bu süre sonunda başka bir istek kaydı devralabilir.</summary>
    public TimeSpan IdempotencyInProgressTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan IdempotencyCleanupInterval { get; set; } = TimeSpan.FromMinutes(10);
}
