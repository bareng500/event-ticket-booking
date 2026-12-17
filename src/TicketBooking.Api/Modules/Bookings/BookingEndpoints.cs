using Microsoft.AspNetCore.Mvc;

namespace TicketBooking.Api.Modules.Bookings;

public static class BookingEndpoints
{
    public static IEndpointRouteBuilder MapBookingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/bookings").WithTags("Bookings");

        group.MapPost("/", async (
                CreateBookingRequest request,
                [FromHeader(Name = IdempotencyMiddleware.HeaderName)] string idempotencyKey,
                BookingService bookings,
                CancellationToken ct) =>
            {
                var booking = await bookings.CreateAsync(request, ct);
                return TypedResults.Created($"/api/bookings/{booking.Id}", booking);
            })
            .WithIdempotency()
            .WithSummary("Koltukları tutar ve ödeme bekleyen (Pending) rezervasyon oluşturur")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapGet("/{bookingId:guid}", async (Guid bookingId, BookingService bookings, CancellationToken ct) =>
                TypedResults.Ok(await bookings.GetAsync(bookingId, ct)))
            .WithSummary("Rezervasyon detayı (koltuklar, biletler, ödemeler)");

        group.MapGet("/", async (string? email, BookingService bookings, CancellationToken ct) =>
                TypedResults.Ok(await bookings.ListByCustomerAsync(email, ct)))
            .WithSummary("Bir müşterinin son rezervasyonları (?email=... zorunlu)")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapPost("/{bookingId:guid}/cancel", async (Guid bookingId, BookingService bookings, CancellationToken ct) =>
                TypedResults.Ok(await bookings.CancelAsync(bookingId, ct)))
            .WithSummary("Ödenmemiş rezervasyonu iptal eder ve koltukları bırakır (doğal olarak idempotent)")
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}
