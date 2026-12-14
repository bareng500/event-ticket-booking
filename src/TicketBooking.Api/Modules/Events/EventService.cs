namespace TicketBooking.Api.Modules.Events;

public sealed class EventService(AppDbContext db, TimeProvider clock)
{
    private const int MaxSeatsPerEvent = 5000;
    private const decimal MaxSeatPrice = 1_000_000m;

    public async Task<IReadOnlyList<EventResponse>> ListAsync(CancellationToken cancellationToken) =>
        await ProjectToResponse(db.Events.AsNoTracking().OrderBy(e => e.StartsAt))
            .ToListAsync(cancellationToken);

    public async Task<EventResponse> GetAsync(Guid eventId, CancellationToken cancellationToken) =>
        await ProjectToResponse(db.Events.AsNoTracking().Where(e => e.Id == eventId))
            .FirstOrDefaultAsync(cancellationToken)
        ?? throw new NotFoundException("EVENT_NOT_FOUND", "Etkinlik bulunamadı.");

    /// <summary>Etkinliği ve salon düzeninden üretilen koltuk envanterini tek transaction'da oluşturur.</summary>
    public async Task<EventResponse> CreateAsync(CreateEventRequest request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();

        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200)
            throw new BadRequestException("INVALID_NAME", "Etkinlik adı zorunludur (en fazla 200 karakter).");
        if (string.IsNullOrWhiteSpace(request.Venue) || request.Venue.Length > 200)
            throw new BadRequestException("INVALID_VENUE", "Mekân zorunludur (en fazla 200 karakter).");
        if (request.StartsAt <= now)
            throw new BadRequestException("INVALID_START", "Etkinlik tarihi gelecekte olmalıdır.");
        if (request.Sections is not { Count: > 0 })
            throw new BadRequestException("SECTIONS_REQUIRED", "En az bir bölüm (section) tanımlanmalıdır.");

        foreach (var section in request.Sections)
        {
            // "sections": [null] gibi bir gövde 500 yerine anlaşılır bir 400 dönsün.
            if (section is null)
                throw new BadRequestException("INVALID_SECTION", "Bölüm tanımı boş olamaz.");
            if (string.IsNullOrWhiteSpace(section.Name) || section.Name.Length > 50)
                throw new BadRequestException("INVALID_SECTION", "Bölüm adı zorunludur (en fazla 50 karakter).");
            if (section.Rows is < 1 or > 50 || section.SeatsPerRow is < 1 or > 100)
                throw new BadRequestException("INVALID_SECTION", $"'{section.Name}': sıra sayısı 1-50, sıradaki koltuk sayısı 1-100 olmalıdır.");
            // Fiyat sütunu numeric(12,2): fazla ondalık sessizce yuvarlanır, çok büyük değer ise
            // veritabanında taşma hatasıyla 500'e dönüşürdü. Rezervasyon toplamının da sığması için üst sınır var.
            if (section.Price <= 0 || section.Price > MaxSeatPrice || decimal.Round(section.Price, 2) != section.Price)
                throw new BadRequestException("INVALID_PRICE",
                    $"'{section.Name}': fiyat pozitif, en fazla {MaxSeatPrice:0} ve en çok 2 ondalık basamaklı olmalıdır.");
        }

        if (request.Sections.Select(s => s.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Sections.Count)
            throw new BadRequestException("DUPLICATE_SECTION", "Bölüm adları benzersiz olmalıdır.");
        if (request.Sections.Sum(s => s.Rows * s.SeatsPerRow) > MaxSeatsPerEvent)
            throw new BadRequestException("TOO_MANY_SEATS", $"Bir etkinlikte en fazla {MaxSeatsPerEvent} koltuk olabilir.");

        var ev = new Event
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            Venue = request.Venue.Trim(),
            StartsAt = request.StartsAt.ToUniversalTime(),
            CreatedAt = now
        };
        var seats = SeatLayout.Generate(ev.Id, request.Sections);

        db.Events.Add(ev);
        db.Seats.AddRange(seats);
        await db.SaveChangesAsync(cancellationToken);

        return new EventResponse(ev.Id, ev.Name, ev.Venue, ev.StartsAt, seats.Count, seats.Count, 0, 0);
    }

    private static IQueryable<EventResponse> ProjectToResponse(IQueryable<Event> events) =>
        events.Select(e => new EventResponse(
            e.Id,
            e.Name,
            e.Venue,
            e.StartsAt,
            e.Seats.Count,
            e.Seats.Count(s => s.Status == SeatStatus.Available),
            e.Seats.Count(s => s.Status == SeatStatus.Held),
            e.Seats.Count(s => s.Status == SeatStatus.Sold)));
}
