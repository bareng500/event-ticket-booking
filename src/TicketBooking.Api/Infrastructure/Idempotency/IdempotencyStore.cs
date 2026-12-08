namespace TicketBooking.Api.Infrastructure.Idempotency;

public enum IdempotencyOutcome
{
    /// <summary>Bu istek anahtarın sahibi oldu; işleyici çalıştırılmalı.</summary>
    Started,

    /// <summary>Aynı istek daha önce tamamlanmış; saklı yanıt tekrar oynatılmalı.</summary>
    Replay,

    /// <summary>Aynı anahtarla bir istek hâlâ işleniyor.</summary>
    InProgress,

    /// <summary>Anahtar daha önce FARKLI bir istekle kullanılmış.</summary>
    FingerprintMismatch
}

public sealed record IdempotencyBeginResult(IdempotencyOutcome Outcome, IdempotencyRecord? Record = null);

/// <summary>
/// Idempotency kayıtlarını PostgreSQL'de tutar. Her çağrı kendi kısa ömürlü DbContext'ini kullanır;
/// böylece istek işleyicisinin DbContext'inden ve transaction'ından bağımsızdır.
/// </summary>
public sealed class IdempotencyStore(
    IDbContextFactory<AppDbContext> dbFactory,
    TimeProvider clock,
    IOptions<TicketingOptions> options)
{
    public async Task<IdempotencyBeginResult> TryBeginAsync(string key, string fingerprint, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var now = clock.GetUtcNow();
            var lockedUntil = now + settings.IdempotencyInProgressTimeout;
            var expiresAt = now + settings.IdempotencyRetention;
            var status = nameof(IdempotencyStatus.InProgress);

            // Atomik "yoksa ekle": aynı anahtarla yarışan isteklerden yalnızca biri satır ekleyebilir (PRIMARY KEY).
            var inserted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "IdempotencyRecords" ("Key", "RequestFingerprint", "Status", "CreatedAt", "LockedUntil", "ExpiresAt")
                VALUES ({key}, {fingerprint}, {status}, {now}, {lockedUntil}, {expiresAt})
                ON CONFLICT ("Key") DO NOTHING
                """, cancellationToken);

            if (inserted == 1)
                return new IdempotencyBeginResult(IdempotencyOutcome.Started);

            var existing = await db.IdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Key == key, cancellationToken);

            if (existing is null)
                continue; // Arada serbest bırakıldı (ör. önceki deneme 5xx aldı) → tekrar eklemeyi dene.

            if (!string.Equals(existing.RequestFingerprint, fingerprint, StringComparison.Ordinal))
                return new IdempotencyBeginResult(IdempotencyOutcome.FingerprintMismatch);

            if (existing.Status == IdempotencyStatus.Completed)
                return new IdempotencyBeginResult(IdempotencyOutcome.Replay, existing);

            if (existing.LockedUntil > now)
                return new IdempotencyBeginResult(IdempotencyOutcome.InProgress);

            // Sahibi çökmüş / zaman aşımına uğramış InProgress kaydı → compare-and-set ile devral.
            var takenOver = await db.IdempotencyRecords
                .Where(r => r.Key == key && r.Status == IdempotencyStatus.InProgress && r.LockedUntil <= now)
                .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.LockedUntil, lockedUntil), cancellationToken);

            return new IdempotencyBeginResult(takenOver == 1 ? IdempotencyOutcome.Started : IdempotencyOutcome.InProgress);
        }

        return new IdempotencyBeginResult(IdempotencyOutcome.InProgress);
    }

    public async Task CompleteAsync(
        string key,
        int statusCode,
        string? contentType,
        string? location,
        string? body,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = clock.GetUtcNow();

        await db.IdempotencyRecords
            .Where(r => r.Key == key)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.Status, IdempotencyStatus.Completed)
                .SetProperty(r => r.ResponseStatusCode, statusCode)
                .SetProperty(r => r.ResponseContentType, contentType)
                .SetProperty(r => r.ResponseLocation, location)
                .SetProperty(r => r.ResponseBody, body)
                .SetProperty(r => r.CompletedAt, now), cancellationToken);
    }

    /// <summary>Geçici hatada kaydı siler; istemci aynı anahtarla güvenle tekrar deneyebilir.</summary>
    public async Task ReleaseAsync(string key, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.IdempotencyRecords
            .Where(r => r.Key == key && r.Status == IdempotencyStatus.InProgress)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = clock.GetUtcNow();
        return await db.IdempotencyRecords
            .Where(r => r.ExpiresAt <= now)
            .ExecuteDeleteAsync(cancellationToken);
    }
}
