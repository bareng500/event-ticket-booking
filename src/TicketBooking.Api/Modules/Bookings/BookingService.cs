using System.Security.Cryptography;

namespace TicketBooking.Api.Modules.Bookings;

/// <summary>Rezervasyon yaşam döngüsü: Pending (koltuklar tutuldu) → Confirmed | Cancelled | Expired.</summary>
public sealed class BookingService(
    AppDbContext db,
    SeatInventoryService inventory,
    IDistributedLock distributedLock,
    TimeProvider clock,
    IOptions<TicketingOptions> options,
    ILogger<BookingService> logger)
{
    private const string TicketCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string BookingLockKey(Guid bookingId) => $"ticketing:lock:booking:{bookingId}";

    /// <summary>Koltukları tutar ve ödeme bekleyen (Pending) bir rezervasyon oluşturur.</summary>
    public async Task<BookingResponse> CreateAsync(CreateBookingRequest request, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var seatIds = request.SeatIds?.Distinct().ToList() ?? [];
        var email = request.CustomerEmail?.Trim().ToLowerInvariant();

        if (request.EventId == Guid.Empty)
            throw new BadRequestException("EVENT_REQUIRED", "eventId zorunludur.");
        if (seatIds.Count == 0)
            throw new BadRequestException("SEATS_REQUIRED", "En az bir koltuk seçmelisiniz.");
        if (seatIds.Count > settings.MaxSeatsPerBooking)
            throw new BadRequestException("TOO_MANY_SEATS", $"Bir rezervasyonda en fazla {settings.MaxSeatsPerBooking} koltuk seçilebilir.");
        if (string.IsNullOrEmpty(email) || !email.Contains('@') || email.Length > 320)
            throw new BadRequestException("INVALID_EMAIL", "Geçerli bir e-posta adresi girin.");

        var ev = await db.Events.AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.EventId, cancellationToken)
                 ?? throw new NotFoundException("EVENT_NOT_FOUND", "Etkinlik bulunamadı.");
        var now = clock.GetUtcNow();
        if (ev.StartsAt <= now)
            throw new ConflictException("SALES_CLOSED", "Etkinlik başladığı için satış kapalı.");

        // KATMAN 1 — Dağıtık kilit: aynı koltuk(lar) üzerinde tüm replikalar genelinde tek bir istek ilerler.
        // 'await using' sırası önemli: kilit, transaction commit edildikten SONRA bırakılır.
        await using var seatLock = await inventory.LockSeatsAsync(ev.Id, seatIds, cancellationToken);

        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            EventId = ev.Id,
            CustomerEmail = email,
            Status = BookingStatus.Pending,
            Currency = settings.Currency,
            CreatedAt = now,
            ExpiresAt = now + settings.HoldDuration
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // KATMAN 2 — Optimistic concurrency: koltuklar Held'e çekilir, Version kontrolü SaveChanges'ta yapılır.
        var seats = await inventory.HoldAsync(ev.Id, seatIds, booking.Id, booking.ExpiresAt, cancellationToken);
        booking.Items = seats
            .Select(seat => new BookingItem
            {
                Id = Guid.NewGuid(),
                BookingId = booking.Id,
                SeatId = seat.Id,
                SeatLabel = seat.Label,
                Price = seat.Price
            })
            .ToList();
        booking.TotalAmount = booking.Items.Sum(i => i.Price);

        db.Bookings.Add(booking);
        db.AddOutboxMessage(BookingEventTypes.BookingCreated, BookingEventPayload.From(booking, ev.Name, ev.StartsAt), now);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("SEAT_CONFLICT", "Koltuklardan biri az önce başka bir kullanıcı tarafından alındı.");
        }

        await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Rezervasyon {BookingId}: {SeatCount} koltuk {ExpiresAt:O} tarihine kadar tutuluyor.",
            booking.Id, seats.Count, booking.ExpiresAt);

        return ToResponse(booking, ev.Name, []);
    }

    public async Task<BookingResponse> GetAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var booking = await db.Bookings
                          .AsNoTracking()
                          .Include(b => b.Event)
                          .Include(b => b.Items)
                          .Include(b => b.Tickets)
                          .AsSplitQuery()
                          .FirstOrDefaultAsync(b => b.Id == bookingId, cancellationToken)
                      ?? throw new NotFoundException("BOOKING_NOT_FOUND", "Rezervasyon bulunamadı.");

        var payments = await db.Payments
            .AsNoTracking()
            .Where(p => p.BookingId == bookingId)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

        return ToResponse(booking, booking.Event.Name, payments);
    }

    /// <summary>Müşterinin en yeni 50 rezervasyonu. E-posta, oluşturmadaki gibi kırpılıp küçük harfe çevrilerek aranır.</summary>
    public async Task<IReadOnlyList<BookingResponse>> ListByCustomerAsync(string? email, CancellationToken cancellationToken)
    {
        // Parametre eksikse çerçevenin bağlama hatası (Development'ta "gövde geçerli JSON olmalı" mesajı,
        // diğer ortamlarda code alanı olmayan bir 400) yerine diğer doğrulamalar gibi ProblemDetails + code dönülür;
        // boşluktan ibaret değer de sessizce boş liste döndürmez.
        if (string.IsNullOrWhiteSpace(email))
            throw new BadRequestException("EMAIL_REQUIRED", "email sorgu parametresi zorunludur (ör. /api/bookings?email=ali@example.com).");

        var normalized = email.Trim().ToLowerInvariant();
        var bookings = await db.Bookings
            .AsNoTracking()
            .Include(b => b.Event)
            .Include(b => b.Items)
            .Include(b => b.Tickets)
            .AsSplitQuery()
            .Where(b => b.CustomerEmail == normalized)
            .OrderByDescending(b => b.CreatedAt)
            .Take(50)
            .ToListAsync(cancellationToken);

        var bookingIds = bookings.Select(b => b.Id).ToList();
        var payments = await db.Payments
            .AsNoTracking()
            .Where(p => bookingIds.Contains(p.BookingId))
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

        return bookings
            .Select(b => ToResponse(b, b.Event.Name, payments.Where(p => p.BookingId == b.Id).ToList()))
            .ToList();
    }

    /// <summary>Ödenmemiş rezervasyonu iptal eder. Doğal olarak idempotenttir: zaten iptalse aynı sonucu döner.</summary>
    public async Task<BookingResponse> CancelAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        await using var bookingLock = await LockBookingAsync(bookingId, cancellationToken);

        var booking = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, cancellationToken)
                      ?? throw new NotFoundException("BOOKING_NOT_FOUND", "Rezervasyon bulunamadı.");

        switch (booking.Status)
        {
            case BookingStatus.Cancelled:
                return await GetAsync(bookingId, cancellationToken);
            case BookingStatus.Confirmed:
                throw new ConflictException("BOOKING_ALREADY_CONFIRMED", "Ödemesi alınmış rezervasyon bu demoda iptal edilemez.");
            case BookingStatus.Expired:
                throw new ConflictException("BOOKING_EXPIRED", "Rezervasyonun süresi zaten dolmuş.");
        }

        if (!await CloseAsync(bookingId, BookingStatus.Cancelled, onlyIfOverdue: false, cancellationToken))
            throw new ConflictException("BOOKING_STATE_CHANGED", "Rezervasyonun durumu az önce değişti. Lütfen tekrar sorgulayın.");

        logger.LogInformation("Rezervasyon {BookingId} iptal edildi; koltuklar serbest bırakıldı.", bookingId);
        return await GetAsync(bookingId, cancellationToken);
    }

    /// <summary>
    /// Süresi dolan Pending rezervasyonları Expired yapar ve koltukları bırakır. Her replikada çalışır:
    /// rezervasyon kilidi o an ödemesi süren rezervasyonu atlatır; koşullu UPDATE aynı rezervasyonun iki kez
    /// işlenmesini engeller.
    /// </summary>
    public async Task<int> ExpireOverdueAsync(int batchSize, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var now = clock.GetUtcNow();
        var dueIds = await db.Bookings
            .AsNoTracking()
            .Where(b => b.Status == BookingStatus.Pending && b.ExpiresAt <= now)
            .OrderBy(b => b.ExpiresAt)
            .Select(b => b.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        var expired = 0;
        foreach (var bookingId in dueIds)
        {
            // Ödeme o an sürüyorsa kilit başkasındadır → bekleme, bir sonraki turda tekrar denenir.
            await using var bookingLock = await distributedLock.TryAcquireAsync(
                BookingLockKey(bookingId), settings.BookingLockTtl, TimeSpan.Zero, cancellationToken);
            if (bookingLock is null)
                continue;

            if (await CloseAsync(bookingId, BookingStatus.Expired, onlyIfOverdue: true, cancellationToken))
                expired++;
        }

        return expired;
    }

    /// <summary>Aynı rezervasyon üzerindeki ödeme / iptal / süre aşımı / mutabakat işlemlerini serileştirir.</summary>
    public async Task<ILockHandle> LockBookingAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        return await distributedLock.TryAcquireAsync(BookingLockKey(bookingId), settings.BookingLockTtl, settings.BookingLockWait, cancellationToken)
               ?? throw new ConflictException("BOOKING_BUSY", "Bu rezervasyon üzerinde şu anda başka bir işlem yürütülüyor. Lütfen tekrar deneyin.");
    }

    /// <summary>
    /// Ödemesi alınmış rezervasyonu onaya hazırlar: koltuklar Held → Sold (compare-and-set), biletler kesilir,
    /// outbox'a olay eklenir. ÇAĞIRANIN transaction'ı içinde çalışır; SaveChanges'ı çağıran yapar.
    /// Koltuklar artık bu rezervasyonda değilse (tutma süresi dolmuş) <c>false</c> döner.
    /// </summary>
    /// <param name="booking">Items ve Event ile birlikte, izlenen (tracked) rezervasyon.</param>
    public async Task<bool> TryStageConfirmationAsync(Booking booking, CancellationToken cancellationToken)
    {
        var sold = await inventory.MarkSoldAsync(booking.Id, cancellationToken);
        if (sold != booking.Items.Count)
            return false;

        var now = clock.GetUtcNow();
        booking.Status = BookingStatus.Confirmed;
        booking.ConfirmedAt = now;
        booking.Version++;

        var tickets = booking.Items
            .Select(item => new Ticket
            {
                Id = Guid.NewGuid(),
                BookingId = booking.Id,
                EventId = booking.EventId,
                SeatId = item.SeatId,
                SeatLabel = item.SeatLabel,
                Code = NewTicketCode(),
                IssuedAt = now
            })
            .ToList();
        db.Tickets.AddRange(tickets);

        var ticketCodes = tickets.Select(t => $"{t.Code} ({t.SeatLabel})").ToList();
        db.AddOutboxMessage(
            BookingEventTypes.BookingConfirmed,
            BookingEventPayload.From(booking, booking.Event.Name, booking.Event.StartsAt, ticketCodes),
            now);

        return true;
    }

    /// <summary>Pending → Cancelled/Expired geçişi + koltukların bırakılması + outbox olayı; hepsi tek transaction.</summary>
    private async Task<bool> CloseAsync(Guid bookingId, BookingStatus targetStatus, bool onlyIfOverdue, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var query = db.Bookings.Where(b => b.Id == bookingId && b.Status == BookingStatus.Pending);
        if (onlyIfOverdue)
            query = query.Where(b => b.ExpiresAt <= now);

        // Compare-and-set: durum arada değiştiyse (ödeme onayladı / başka replika işledi) 0 satır etkilenir.
        var changed = await query.ExecuteUpdateAsync(setters => setters
            .SetProperty(b => b.Status, targetStatus)
            .SetProperty(b => b.ClosedAt, now)
            .SetProperty(b => b.Version, b => b.Version + 1), cancellationToken);
        if (changed == 0)
            return false;

        await inventory.ReleaseAsync(bookingId, cancellationToken);

        var booking = await db.Bookings
            .AsNoTracking()
            .Include(b => b.Event)
            .Include(b => b.Items)
            .FirstAsync(b => b.Id == bookingId, cancellationToken);
        var eventType = targetStatus == BookingStatus.Expired
            ? BookingEventTypes.BookingExpired
            : BookingEventTypes.BookingCancelled;
        db.AddOutboxMessage(eventType, BookingEventPayload.From(booking, booking.Event.Name, booking.Event.StartsAt), now);

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static string NewTicketCode() => "TKT-" + RandomNumberGenerator.GetString(TicketCodeAlphabet, 10);

    private static BookingResponse ToResponse(Booking booking, string eventName, IReadOnlyList<Payment> payments) =>
        new(
            booking.Id,
            booking.EventId,
            eventName,
            booking.CustomerEmail,
            booking.Status,
            booking.TotalAmount,
            booking.Currency,
            booking.CreatedAt,
            booking.ExpiresAt,
            booking.ConfirmedAt,
            booking.ClosedAt,
            booking.Items
                .OrderBy(i => i.SeatLabel, StringComparer.Ordinal)
                .Select(i => new BookingSeatResponse(i.SeatId, i.SeatLabel, i.Price))
                .ToList(),
            booking.Tickets
                .OrderBy(t => t.SeatLabel, StringComparer.Ordinal)
                .Select(t => new TicketResponse(t.Code, t.SeatId, t.SeatLabel, t.IssuedAt))
                .ToList(),
            payments
                .Select(p => new BookingPaymentResponse(
                    p.Id, p.Status, p.Amount, p.Currency, p.ProviderChargeId, p.ProviderRefundId,
                    p.FailureReason, p.CreatedAt, p.UpdatedAt))
                .ToList());
}
