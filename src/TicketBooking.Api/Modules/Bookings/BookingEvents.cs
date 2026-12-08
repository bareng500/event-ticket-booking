namespace TicketBooking.Api.Modules.Bookings;

/// <summary>Outbox'a yazılan olay tipleri.</summary>
public static class BookingEventTypes
{
    public const string BookingCreated = "booking.created";
    public const string BookingConfirmed = "booking.confirmed";
    public const string BookingCancelled = "booking.cancelled";
    public const string BookingExpired = "booking.expired";
    public const string PaymentRefunded = "payment.refunded";
}

/// <summary>
/// Bildirim üretmek için gereken her şeyi taşıyan olay verisi. Tüketici veritabanına tekrar gitmek
/// zorunda kalmaz ve olay, oluştuğu andaki durumu yansıtır.
/// </summary>
public sealed record BookingEventPayload(
    Guid BookingId,
    string CustomerEmail,
    string EventName,
    DateTimeOffset EventStartsAt,
    IReadOnlyList<string> Seats,
    decimal TotalAmount,
    string Currency,
    DateTimeOffset? HoldExpiresAt = null,
    IReadOnlyList<string>? TicketCodes = null,
    string? Reason = null)
{
    public static BookingEventPayload From(
        Booking booking,
        string eventName,
        DateTimeOffset eventStartsAt,
        IReadOnlyList<string>? ticketCodes = null,
        string? reason = null) =>
        new(
            booking.Id,
            booking.CustomerEmail,
            eventName,
            eventStartsAt,
            booking.Items.Select(i => i.SeatLabel).OrderBy(label => label, StringComparer.Ordinal).ToList(),
            booking.TotalAmount,
            booking.Currency,
            booking.ExpiresAt,
            ticketCodes,
            reason);
}
