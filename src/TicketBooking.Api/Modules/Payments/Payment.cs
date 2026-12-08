using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TicketBooking.Api.Modules.Payments;

public enum PaymentStatus
{
    /// <summary>Kayıt oluşturuldu / sağlayıcı çağrıldı, sonuç henüz kesin değil.</summary>
    Pending,
    Succeeded,
    Failed,
    Refunded
}

/// <summary>
/// Bir ödeme denemesi. Sağlayıcıya gidecek idempotency anahtarı, sağlayıcı çağrılmadan ÖNCE bu kayıtla
/// birlikte kalıcı hale getirilir; yeniden denemeler aynı anahtarı kullanır ve çift çekim oluşmaz.
/// </summary>
public sealed class Payment
{
    public Guid Id { get; set; }

    public Guid BookingId { get; set; }

    public decimal Amount { get; set; }

    public string Currency { get; set; } = default!;

    public PaymentStatus Status { get; set; }

    public string ProviderIdempotencyKey { get; set; } = default!;

    public string? ProviderChargeId { get; set; }

    public string? ProviderRefundId { get; set; }

    public string? FailureReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public int Version { get; set; }
}

internal sealed class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Currency).HasMaxLength(3).IsRequired();
        builder.Property(p => p.ProviderIdempotencyKey).HasMaxLength(100).IsRequired();
        builder.Property(p => p.ProviderChargeId).HasMaxLength(100);
        builder.Property(p => p.ProviderRefundId).HasMaxLength(100);
        builder.Property(p => p.FailureReason).HasMaxLength(500);
        builder.Property(p => p.Version).IsConcurrencyToken();
        builder.HasOne<Booking>().WithMany().HasForeignKey(p => p.BookingId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(p => p.ProviderIdempotencyKey).IsUnique();
        builder.HasIndex(p => p.BookingId, "IX_Payments_BookingId");

        // Bir rezervasyonun aynı anda en fazla BİR aktif (Pending/Succeeded) ödemesi olabilir (kısmi UNIQUE index).
        builder.HasIndex(p => p.BookingId, "UX_Payments_ActivePerBooking")
            .IsUnique()
            .HasFilter("\"Status\" IN ('Pending', 'Succeeded')");
    }
}
