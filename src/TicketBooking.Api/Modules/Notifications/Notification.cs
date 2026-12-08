using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TicketBooking.Api.Modules.Notifications;

/// <summary>Gönderilmiş bildirim kaydı. <see cref="OutboxMessageId"/> UNIQUE: aynı olay için ikinci kayıt oluşmaz.</summary>
public sealed class Notification
{
    public Guid Id { get; set; }

    public Guid OutboxMessageId { get; set; }

    public Guid BookingId { get; set; }

    public string Type { get; set; } = default!;

    public string Channel { get; set; } = default!;

    public string Recipient { get; set; } = default!;

    public string Subject { get; set; } = default!;

    public string Body { get; set; } = default!;

    public DateTimeOffset SentAt { get; set; }
}

internal sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.HasKey(n => n.Id);
        builder.Property(n => n.Type).HasMaxLength(100).IsRequired();
        builder.Property(n => n.Channel).HasMaxLength(20).IsRequired();
        builder.Property(n => n.Recipient).HasMaxLength(320).IsRequired();
        builder.Property(n => n.Subject).HasMaxLength(300).IsRequired();
        builder.Property(n => n.Body).IsRequired();
        builder.HasIndex(n => n.OutboxMessageId).IsUnique();
        builder.HasIndex(n => n.Recipient);
    }
}
