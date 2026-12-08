using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TicketBooking.Api.Modules.Bookings;

/// <summary>Rezervasyon durum makinesi: Pending → Confirmed | Cancelled | Expired.</summary>
public enum BookingStatus
{
    /// <summary>Koltuklar tutuldu, ödeme bekleniyor.</summary>
    Pending,
    Confirmed,
    Cancelled,
    Expired
}

public sealed class Booking
{
    public Guid Id { get; set; }

    public Guid EventId { get; set; }

    public Event Event { get; set; } = default!;

    public string CustomerEmail { get; set; } = default!;

    public BookingStatus Status { get; set; }

    public decimal TotalAmount { get; set; }

    public string Currency { get; set; } = default!;

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Koltuk tutma süresinin bittiği an. Bu ana kadar ödeme yapılmazsa rezervasyon "Expired" olur.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? ConfirmedAt { get; set; }

    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>Optimistic concurrency token (ödeme onayı ile süre aşımı yarışını yakalar).</summary>
    public int Version { get; set; }

    public List<BookingItem> Items { get; set; } = [];

    public List<Ticket> Tickets { get; set; } = [];
}

public sealed class BookingItem
{
    public Guid Id { get; set; }

    public Guid BookingId { get; set; }

    public Guid SeatId { get; set; }

    public string SeatLabel { get; set; } = default!;

    /// <summary>Rezervasyon anındaki fiyat (sonradan değişen fiyattan etkilenmez).</summary>
    public decimal Price { get; set; }
}

/// <summary>Ödeme sonrası kesilen bilet.</summary>
public sealed class Ticket
{
    public Guid Id { get; set; }

    public Guid BookingId { get; set; }

    public Guid EventId { get; set; }

    public Guid SeatId { get; set; }

    public string SeatLabel { get; set; } = default!;

    public string Code { get; set; } = default!;

    public DateTimeOffset IssuedAt { get; set; }
}

internal sealed class BookingConfiguration : IEntityTypeConfiguration<Booking>
{
    public void Configure(EntityTypeBuilder<Booking> builder)
    {
        builder.HasKey(b => b.Id);
        builder.Property(b => b.CustomerEmail).HasMaxLength(320).IsRequired();
        builder.Property(b => b.Currency).HasMaxLength(3).IsRequired();
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.HasOne(b => b.Event).WithMany().HasForeignKey(b => b.EventId).OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(b => b.Items).WithOne().HasForeignKey(i => i.BookingId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(b => b.Tickets).WithOne().HasForeignKey(t => t.BookingId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(b => new { b.Status, b.ExpiresAt });
        builder.HasIndex(b => b.CustomerEmail);
    }
}

internal sealed class BookingItemConfiguration : IEntityTypeConfiguration<BookingItem>
{
    public void Configure(EntityTypeBuilder<BookingItem> builder)
    {
        builder.HasKey(i => i.Id);
        builder.Property(i => i.SeatLabel).HasMaxLength(80).IsRequired();
    }
}

internal sealed class TicketConfiguration : IEntityTypeConfiguration<Ticket>
{
    public void Configure(EntityTypeBuilder<Ticket> builder)
    {
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Code).HasMaxLength(32).IsRequired();
        builder.Property(t => t.SeatLabel).HasMaxLength(80).IsRequired();
        builder.HasIndex(t => t.Code).IsUnique();

        // SON SAVUNMA HATTI: aynı koltuğa ikinci bir bilet veritabanı seviyesinde yazılamaz.
        builder.HasIndex(t => t.SeatId).IsUnique();
    }
}
