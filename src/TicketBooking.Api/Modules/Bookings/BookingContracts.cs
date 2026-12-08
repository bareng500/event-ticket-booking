namespace TicketBooking.Api.Modules.Bookings;

public sealed record CreateBookingRequest(Guid EventId, List<Guid>? SeatIds, string? CustomerEmail);

public sealed record BookingSeatResponse(Guid SeatId, string Label, decimal Price);

public sealed record TicketResponse(string Code, Guid SeatId, string SeatLabel, DateTimeOffset IssuedAt);

public sealed record BookingPaymentResponse(
    Guid Id,
    PaymentStatus Status,
    decimal Amount,
    string Currency,
    string? ProviderChargeId,
    string? ProviderRefundId,
    string? FailureReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record BookingResponse(
    Guid Id,
    Guid EventId,
    string EventName,
    string CustomerEmail,
    BookingStatus Status,
    decimal TotalAmount,
    string Currency,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ConfirmedAt,
    DateTimeOffset? ClosedAt,
    IReadOnlyList<BookingSeatResponse> Seats,
    IReadOnlyList<TicketResponse> Tickets,
    IReadOnlyList<BookingPaymentResponse> Payments);
