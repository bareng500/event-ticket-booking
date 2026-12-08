namespace TicketBooking.Api.Modules.Events;

public sealed record CreateEventRequest(
    string? Name,
    string? Venue,
    DateTimeOffset StartsAt,
    List<SectionLayout>? Sections);

public sealed record EventResponse(
    Guid Id,
    string Name,
    string Venue,
    DateTimeOffset StartsAt,
    int TotalSeats,
    int AvailableSeats,
    int HeldSeats,
    int SoldSeats);
