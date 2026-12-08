namespace TicketBooking.Api.Modules.Payments;

/// <summary>Test kartları: tok_visa (başarılı), tok_declined (reddedilir), tok_timeout_once (ilk yanıt kaybolur).</summary>
public sealed record PayBookingRequest(string? CardToken);

/// <summary>
/// Ödeme akışı. Kritik kurallar:
/// <list type="bullet">
/// <item>Aynı rezervasyon üzerindeki ödeme / iptal / süre aşımı / mutabakat işlemleri rezervasyon kilidiyle serileştirilir.</item>
/// <item>Sağlayıcı idempotency anahtarı, sağlayıcı çağrılmadan ÖNCE DB'ye yazılır; yeniden denemeler aynı anahtarı kullanır.</item>
/// <item>Uzak çağrı sırasında DB transaction'ı açık tutulmaz.</item>
/// <item>Para çekildi ama koltuklar elden gittiyse otomatik iade yapılır (telafi / compensation).</item>
/// </list>
/// </summary>
public sealed class PaymentService(
    AppDbContext db,
    BookingService bookings,
    IPaymentGateway gateway,
    IDistributedLock distributedLock,
    TimeProvider clock,
    IOptions<TicketingOptions> options,
    ILogger<PaymentService> logger)
{
    public async Task<BookingResponse> PayAsync(Guid bookingId, PayBookingRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.CardToken))
            throw new BadRequestException("CARD_TOKEN_REQUIRED", "cardToken zorunludur (ör. tok_visa).");
        var cardToken = request.CardToken.Trim();

        await using var bookingLock = await bookings.LockBookingAsync(bookingId, cancellationToken);

        var booking = await LoadBookingAsync(bookingId, cancellationToken)
                      ?? throw new NotFoundException("BOOKING_NOT_FOUND", "Rezervasyon bulunamadı.");

        // Doğal idempotency: zaten onaylandıysa tekrar tahsilat yapma, mevcut durumu döndür.
        if (booking.Status == BookingStatus.Confirmed)
            return await bookings.GetAsync(bookingId, cancellationToken);
        if (booking.Status != BookingStatus.Pending)
            throw new ConflictException("BOOKING_NOT_PAYABLE", $"Rezervasyon ödenebilir durumda değil ({booking.Status}).");
        if (booking.ExpiresAt <= clock.GetUtcNow())
            throw new ConflictException("BOOKING_EXPIRED", "Koltuk tutma süresi doldu; lütfen yeni bir rezervasyon oluşturun.");

        // Önceki deneme yarıda kaldıysa (ör. sağlayıcı zaman aşımı) AYNI kayıt ve AYNI sağlayıcı anahtarı kullanılır.
        var payment = await db.Payments
            .FirstOrDefaultAsync(p => p.BookingId == bookingId && p.Status == PaymentStatus.Pending, cancellationToken);
        if (payment is null)
        {
            var now = clock.GetUtcNow();
            var paymentId = Guid.NewGuid();
            payment = new Payment
            {
                Id = paymentId,
                BookingId = bookingId,
                Amount = booking.TotalAmount,
                Currency = booking.Currency,
                Status = PaymentStatus.Pending,
                ProviderIdempotencyKey = $"charge-{paymentId:N}",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Payments.Add(payment);
            await db.SaveChangesAsync(cancellationToken); // sağlayıcı çağrısından ÖNCE kalıcı
        }

        ChargeResult charge;
        try
        {
            charge = await gateway.ChargeAsync(
                new ChargeRequest(payment.ProviderIdempotencyKey, payment.Amount, payment.Currency, cardToken, booking.CustomerEmail),
                cancellationToken);
        }
        catch (PaymentGatewayUnavailableException ex)
        {
            // Sonuç belirsiz: ödeme kaydı Pending kalır. İstemci tekrar denerse aynı sağlayıcı anahtarı kullanılır;
            // hiç denemezse PaymentReconciliationWorker sonuçlandırır.
            logger.LogWarning("Ödeme sağlayıcısı yanıt vermedi (payment {PaymentId}): {Message}", payment.Id, ex.Message);
            throw new ServiceUnavailableException("PAYMENT_PROVIDER_UNAVAILABLE",
                "Ödeme sağlayıcısından yanıt alınamadı. Aynı Idempotency-Key ile tekrar deneyebilirsiniz; çift çekim yapılmaz.");
        }

        if (!charge.Succeeded)
        {
            payment.Status = PaymentStatus.Failed;
            payment.FailureReason = charge.FailureReason;
            payment.UpdatedAt = clock.GetUtcNow();
            payment.Version++;
            await db.SaveChangesAsync(cancellationToken);
            throw new PaymentDeclinedException(charge.FailureReason ?? "Ödeme reddedildi.");
        }

        var chargeId = charge.ChargeId ?? throw new InvalidOperationException("Sağlayıcı charge id döndürmedi.");
        if (await TryCompleteAsync(booking, payment, chargeId, cancellationToken))
        {
            logger.LogInformation("Rezervasyon {BookingId} ödendi ve onaylandı (charge {ChargeId}).", bookingId, chargeId);
            return await bookings.GetAsync(bookingId, cancellationToken);
        }

        await RefundAsync(payment.Id, chargeId, "Koltuk tutma süresi ödeme tamamlanmadan doldu.", cancellationToken);
        throw new ConflictException("HOLD_LOST",
            "Ödeme alındı ancak koltuk tutma süresi dolmuştu; ödemeniz otomatik olarak iade edildi.");
    }

    /// <summary>
    /// Mutabakat: sonucu belirsiz kalmış (uzun süredir Pending) ödemeleri sağlayıcıdan sorgulayıp sonuçlandırır.
    /// Örn. sağlayıcı çekimi yaptı ama yanıt bize ulaşmadı ve istemci bir daha denemedi.
    /// </summary>
    public async Task<int> ReconcileStalePaymentsAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var threshold = clock.GetUtcNow() - settings.PaymentReconciliationAge;
        var stale = await db.Payments
            .AsNoTracking()
            .Where(p => p.Status == PaymentStatus.Pending && p.UpdatedAt <= threshold)
            .OrderBy(p => p.UpdatedAt)
            .Select(p => new { p.Id, p.BookingId })
            .Take(50)
            .ToListAsync(cancellationToken);

        var reconciled = 0;
        foreach (var item in stale)
        {
            // Ödeme o anda aktif olarak işleniyorsa kilit başkasındadır → atla.
            await using var bookingLock = await distributedLock.TryAcquireAsync(
                BookingService.BookingLockKey(item.BookingId), settings.BookingLockTtl, TimeSpan.Zero, cancellationToken);
            if (bookingLock is null)
                continue;

            db.ChangeTracker.Clear();
            var payment = await db.Payments.FirstAsync(p => p.Id == item.Id, cancellationToken);
            if (payment.Status != PaymentStatus.Pending)
                continue;

            var charge = await gateway.FindChargeAsync(payment.ProviderIdempotencyKey, cancellationToken);
            if (charge is not { Succeeded: true, ChargeId: not null })
            {
                payment.Status = PaymentStatus.Failed;
                payment.FailureReason = charge?.FailureReason ?? "Sağlayıcıda tamamlanmış çekim yok (yarıda kalan ödeme).";
                payment.UpdatedAt = clock.GetUtcNow();
                payment.Version++;
                await db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                var booking = await LoadBookingAsync(payment.BookingId, cancellationToken);
                var stillHeld = booking is { Status: BookingStatus.Pending } && booking.ExpiresAt > clock.GetUtcNow();
                var confirmed = stillHeld && await TryCompleteAsync(booking!, payment, charge.ChargeId, cancellationToken);
                if (!confirmed)
                    await RefundAsync(payment.Id, charge.ChargeId, "Ödeme sonucu belirsiz kaldı ve rezervasyon artık geçerli değil.", cancellationToken);
            }

            logger.LogInformation("Ödeme {PaymentId} mutabakatla sonuçlandırıldı.", item.Id);
            reconciled++;
        }

        return reconciled;
    }

    private Task<Booking?> LoadBookingAsync(Guid bookingId, CancellationToken cancellationToken) =>
        db.Bookings
            .Include(b => b.Event)
            .Include(b => b.Items)
            .FirstOrDefaultAsync(b => b.Id == bookingId, cancellationToken);

    /// <summary>Tek transaction: koltuklar Sold (CAS) + biletler + rezervasyon Confirmed + ödeme Succeeded + outbox.</summary>
    private async Task<bool> TryCompleteAsync(Booking booking, Payment payment, string chargeId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        if (!await bookings.TryStageConfirmationAsync(booking, cancellationToken))
        {
            logger.LogWarning("Rezervasyon {BookingId}: koltuklar artık bu rezervasyonda değil; ödeme iade edilecek.", booking.Id);
            return false; // transaction dispose → rollback
        }

        payment.Status = PaymentStatus.Succeeded;
        payment.ProviderChargeId = chargeId;
        payment.UpdatedAt = clock.GetUtcNow();
        payment.Version++;

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.IsUniqueViolation())
        {
            // Booking.Version değişmiş (süre aşımı işlendi) ya da koltuğa ait bilet zaten var (UNIQUE) → onaylanamaz.
            logger.LogWarning(ex, "Rezervasyon {BookingId} eşzamanlı değişiklik nedeniyle onaylanamadı.", booking.Id);
            return false;
        }
    }

    /// <summary>Telafi: çekilen tutarı iade eder. İade anahtarı ödeme kimliğinden türetilir → tekrar denense bile tek iade.</summary>
    private async Task RefundAsync(Guid paymentId, string chargeId, string reason, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear(); // geri alınan transaction'dan kalan izlenen değişiklikleri at

        var payment = await db.Payments.FirstAsync(p => p.Id == paymentId, cancellationToken);
        if (payment.Status == PaymentStatus.Refunded)
            return;

        var refund = await gateway.RefundAsync(
            new RefundRequest($"refund-{payment.Id:N}", chargeId, payment.Amount, payment.Currency),
            cancellationToken);

        var booking = await db.Bookings
            .AsNoTracking()
            .Include(b => b.Event)
            .Include(b => b.Items)
            .FirstAsync(b => b.Id == payment.BookingId, cancellationToken);
        var now = clock.GetUtcNow();

        payment.Status = PaymentStatus.Refunded;
        payment.ProviderChargeId = chargeId;
        payment.ProviderRefundId = refund.RefundId;
        payment.FailureReason = reason;
        payment.UpdatedAt = now;
        payment.Version++;
        db.AddOutboxMessage(
            BookingEventTypes.PaymentRefunded,
            BookingEventPayload.From(booking, booking.Event.Name, booking.Event.StartsAt, reason: reason),
            now);

        await db.SaveChangesAsync(cancellationToken); // ödeme + outbox tek transaction'da
        logger.LogWarning("Ödeme {PaymentId} iade edildi (refund {RefundId}). Sebep: {Reason}", payment.Id, refund.RefundId, reason);
    }
}
