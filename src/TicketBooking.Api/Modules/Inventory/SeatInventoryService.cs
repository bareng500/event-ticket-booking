namespace TicketBooking.Api.Modules.Inventory;

public sealed record SeatResponse(
    Guid Id,
    string Section,
    string Row,
    int Number,
    string Label,
    decimal Price,
    SeatStatus Status,
    DateTimeOffset? HeldUntil);

/// <summary>
/// Koltuk envanteri. "Aynı koltuğa iki kişi" problemine karşı katmanlı savunma burada uygulanır:
/// <list type="number">
/// <item><see cref="LockSeatsAsync"/> — Redis dağıtık kilit (tüm replikalar arasında, atomik çoklu anahtar).</item>
/// <item><see cref="HoldAsync"/> — optimistic concurrency (<see cref="Seat.Version"/>).</item>
/// <item><see cref="MarkSoldAsync"/> / <see cref="ReleaseAsync"/> — koşullu UPDATE (compare-and-set).</item>
/// <item>Son savunma hattı: <c>Tickets.SeatId</c> UNIQUE kısıtı (bkz. Ticket yapılandırması).</item>
/// </list>
/// </summary>
public sealed class SeatInventoryService(
    AppDbContext db,
    IDistributedLock distributedLock,
    IOptions<TicketingOptions> options)
{
    /// <summary>
    /// <c>{event:...}</c> bir Redis hash tag'idir: Redis Cluster'da aynı etkinliğin tüm koltuk kilitleri
    /// aynı slot'a düşer ve çok anahtarlı Lua betiği atomik çalışabilir.
    /// </summary>
    public static string SeatLockKey(Guid eventId, Guid seatId) => $"ticketing:lock:{{event:{eventId}}}:seat:{seatId}";

    public async Task<IReadOnlyList<SeatResponse>> GetSeatMapAsync(Guid eventId, SeatStatus? status, CancellationToken cancellationToken)
    {
        if (!await db.Events.AnyAsync(e => e.Id == eventId, cancellationToken))
            throw new NotFoundException("EVENT_NOT_FOUND", "Etkinlik bulunamadı.");

        var query = db.Seats.AsNoTracking().Where(s => s.EventId == eventId);
        if (status is not null)
            query = query.Where(s => s.Status == status);

        var seats = await query
            .OrderBy(s => s.Section).ThenBy(s => s.Row).ThenBy(s => s.Number)
            .ToListAsync(cancellationToken);

        return seats
            .Select(s => new SeatResponse(s.Id, s.Section, s.Row, s.Number, s.Label, s.Price, s.Status, s.HeldUntil))
            .ToList();
    }

    /// <summary>
    /// KATMAN 1 — Seçilen koltukların TAMAMI için dağıtık kilidi atomik olarak alır (hepsi ya da hiçbiri).
    /// Başka bir istek bu koltuklardan birini işliyorsa kısa bir beklemenin ardından 409 döner.
    /// </summary>
    public async Task<ILockHandle> LockSeatsAsync(Guid eventId, IEnumerable<Guid> seatIds, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var resources = seatIds.Select(seatId => SeatLockKey(eventId, seatId)).ToList();

        return await distributedLock.TryAcquireAsync(resources, settings.SeatLockTtl, settings.SeatLockWait, cancellationToken)
               ?? throw new ConflictException("SEAT_LOCKED",
                   "Seçtiğiniz koltuklardan biri şu anda başka bir kullanıcı tarafından işleniyor. Lütfen tekrar deneyin.");
    }

    /// <summary>
    /// KATMAN 2 — Koltukları rezervasyon adına "Held" durumuna çeker. Kaydetmez: çağıranın SaveChanges'ı ile yazılır.
    /// <see cref="Seat.Version"/> concurrency token'ı sayesinde, kilit herhangi bir nedenle etkisiz kalsa bile
    /// (TTL doldu, Redis failover...) arada değişmiş bir koltuk için SaveChanges <see cref="DbUpdateConcurrencyException"/> fırlatır.
    /// </summary>
    public async Task<List<Seat>> HoldAsync(
        Guid eventId,
        IReadOnlyCollection<Guid> seatIds,
        Guid bookingId,
        DateTimeOffset heldUntil,
        CancellationToken cancellationToken)
    {
        var ids = seatIds.ToList();
        var seats = await db.Seats
            .Where(s => s.EventId == eventId && ids.Contains(s.Id))
            .ToListAsync(cancellationToken);

        if (seats.Count != ids.Count)
            throw new NotFoundException("SEAT_NOT_FOUND", "Seçilen koltuklardan bazıları bu etkinlikte bulunamadı.");

        var unavailable = seats.Where(s => s.Status != SeatStatus.Available).Select(s => s.Label).ToList();
        if (unavailable.Count > 0)
            throw new ConflictException("SEAT_UNAVAILABLE", $"Koltuk(lar) artık müsait değil: {string.Join(", ", unavailable)}");

        foreach (var seat in seats)
        {
            seat.Status = SeatStatus.Held;
            seat.BookingId = bookingId;
            seat.HeldUntil = heldUntil;
            seat.Version++;
        }

        return seats.OrderBy(s => s.Section).ThenBy(s => s.Row).ThenBy(s => s.Number).ToList();
    }

    /// <summary>
    /// KATMAN 3 — Compare-and-set: yalnızca HÂLÂ bu rezervasyon tarafından tutulan koltukları "Sold" yapar.
    /// Etkilenen satır sayısı beklenenden azsa tutma süresi dolmuş ve koltuk elden gitmiştir.
    /// </summary>
    public Task<int> MarkSoldAsync(Guid bookingId, CancellationToken cancellationToken) =>
        db.Seats
            .Where(s => s.BookingId == bookingId && s.Status == SeatStatus.Held)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.Status, SeatStatus.Sold)
                .SetProperty(s => s.HeldUntil, (DateTimeOffset?)null)
                .SetProperty(s => s.Version, s => s.Version + 1), cancellationToken);

    /// <summary>Rezervasyonun tuttuğu (henüz satılmamış) koltukları koşullu olarak serbest bırakır.</summary>
    public Task<int> ReleaseAsync(Guid bookingId, CancellationToken cancellationToken) =>
        db.Seats
            .Where(s => s.BookingId == bookingId && s.Status == SeatStatus.Held)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.Status, SeatStatus.Available)
                .SetProperty(s => s.BookingId, (Guid?)null)
                .SetProperty(s => s.HeldUntil, (DateTimeOffset?)null)
                .SetProperty(s => s.Version, s => s.Version + 1), cancellationToken);
}
