using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TicketBooking.Api.Infrastructure.Idempotency;

public enum IdempotencyStatus
{
    InProgress,
    Completed
}

/// <summary>Bir Idempotency-Key ile yapılan isteğin parmak izi ve (tamamlandıysa) saklanan yanıtı.</summary>
public sealed class IdempotencyRecord
{
    public string Key { get; set; } = default!;

    /// <summary>SHA-256(method + path + gövde). Aynı anahtar farklı istekle kullanılırsa 422 döner.</summary>
    public string RequestFingerprint { get; set; } = default!;

    public IdempotencyStatus Status { get; set; }

    public int? ResponseStatusCode { get; set; }

    public string? ResponseContentType { get; set; }

    public string? ResponseLocation { get; set; }

    public string? ResponseBody { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>InProgress kaydın "kira" süresi. Sahibi çökerse bu an geçtikten sonra başka istek devralabilir.</summary>
    public DateTimeOffset LockedUntil { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}

internal sealed class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> builder)
    {
        // Ham SQL (INSERT ... ON CONFLICT) bu adları kullanır; açıkça sabitlenir.
        builder.ToTable("IdempotencyRecords");
        builder.HasKey(r => r.Key);
        builder.Property(r => r.Key).HasMaxLength(IdempotencyMiddleware.MaxKeyLength);
        builder.Property(r => r.RequestFingerprint).HasMaxLength(64).IsRequired();
        builder.Property(r => r.ResponseContentType).HasMaxLength(200);
        builder.Property(r => r.ResponseLocation).HasMaxLength(500);
        builder.HasIndex(r => r.ExpiresAt);
    }
}
