using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TicketBooking.Api.Modules.Inventory;

/// <summary>Koltuk durum makinesi: Available → Held (ödeme bekleniyor) → Sold; Held → Available (süre aşımı / iptal).</summary>
public enum SeatStatus
{
    Available,
    Held,
    Sold
}

/// <summary>Bir etkinliğe ait satılabilir koltuk (envanter birimi).</summary>
public sealed class Seat
{
    public Guid Id { get; set; }

    public Guid EventId { get; set; }

    public string Section { get; set; } = default!;

    public string Row { get; set; } = default!;

    public int Number { get; set; }

    public decimal Price { get; set; }

    public SeatStatus Status { get; set; }

    /// <summary>Koltuğu tutan (Held) ya da satın alan (Sold) rezervasyon.</summary>
    public Guid? BookingId { get; set; }

    public DateTimeOffset? HeldUntil { get; set; }

    /// <summary>
    /// Optimistic concurrency token. Her güncellemede artırılır; EF Core UPDATE cümlesine
    /// <c>WHERE "Version" = @eski</c> ekler. Arada başka biri değiştirdiyse 0 satır etkilenir → çakışma.
    /// </summary>
    public int Version { get; set; }

    public string Label => $"{Section}-{Row}{Number}";
}

internal sealed class SeatConfiguration : IEntityTypeConfiguration<Seat>
{
    public void Configure(EntityTypeBuilder<Seat> builder)
    {
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Section).HasMaxLength(50).IsRequired();
        builder.Property(s => s.Row).HasMaxLength(10).IsRequired();
        builder.Property(s => s.Version).IsConcurrencyToken();
        builder.Ignore(s => s.Label);

        // Fiziksel bir koltuk bir etkinlikte yalnızca bir kez tanımlanabilir.
        builder.HasIndex(s => new { s.EventId, s.Section, s.Row, s.Number }).IsUnique();
        builder.HasIndex(s => new { s.EventId, s.Status });
        builder.HasIndex(s => s.BookingId);
    }
}
