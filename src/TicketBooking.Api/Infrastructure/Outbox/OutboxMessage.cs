using System.Text.Json;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TicketBooking.Api.Infrastructure.Outbox;

/// <summary>
/// Transactional Outbox kaydı: iş verisiyle AYNI transaction'da yazılır, arka planda işlenir.
/// Böylece "rezervasyon onaylandı ama bildirim kayboldu" ya da "bildirim gitti ama işlem geri alındı"
/// durumları oluşmaz.
/// </summary>
public sealed class OutboxMessage
{
    public Guid Id { get; set; }

    public string Type { get; set; } = default!;

    public string Payload { get; set; } = default!;

    public DateTimeOffset OccurredAt { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public DateTimeOffset? ProcessedAt { get; set; }

    public int Attempts { get; set; }

    public string? LastError { get; set; }
}

/// <summary>Outbox mesajı tüketicisi. Mesajlar en-az-bir-kez teslim edildiği için idempotent olmalıdır.</summary>
public interface IOutboxMessageHandler
{
    bool CanHandle(string messageType);

    Task HandleAsync(OutboxMessage message, CancellationToken cancellationToken);
}

public static class OutboxDbContextExtensions
{
    /// <summary>Olayı outbox'a ekler. Kalıcı hale gelmesi çağıranın SaveChanges/transaction'ı ile olur.</summary>
    public static OutboxMessage AddOutboxMessage<TPayload>(this AppDbContext db, string type, TPayload payload, DateTimeOffset now)
    {
        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Type = type,
            Payload = JsonSerializer.Serialize(payload, JsonDefaults.Options),
            OccurredAt = now,
            NextAttemptAt = now
        };
        db.OutboxMessages.Add(message);
        return message;
    }
}

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        // Ham SQL (FOR UPDATE SKIP LOCKED) bu adları kullanır; açıkça sabitlenir.
        builder.ToTable("OutboxMessages");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Type).HasMaxLength(100).IsRequired();
        builder.Property(m => m.Payload).HasColumnType("jsonb").IsRequired();
        builder.Property(m => m.LastError).HasMaxLength(2000);
        builder.HasIndex(m => m.NextAttemptAt).HasFilter("\"ProcessedAt\" IS NULL");
    }
}
